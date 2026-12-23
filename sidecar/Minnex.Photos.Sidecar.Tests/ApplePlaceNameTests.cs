using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using static GeodataTestSupport;

/// <summary>
/// Place names from Apple Photos' own record of a photo (osxphotos <c>place</c> and <c>search_info</c>): read from the project's real
/// records, joined with the app's own offline names through the real place stage, and ordered by the setting <c>places.names</c>.
/// The real records have no photo in Norway, where the app's names are the strongest; the Norwegian cases use a record made from
/// a real one with other names, on the library's fixture geodata. That is said where it is used.
/// </summary>
internal static class ApplePlaceNameTests
{
  private static (double Lat, double Lon) Town => GeodataTests.Town;
  private static (double Lat, double Lon) Farmland => GeodataTests.Farmland;

  public static async Task RunAsync(string repoRoot)
  {
    var fixtures = Path.Combine(repoRoot, "sidecar", "Minnex.Photos.Sidecar.Tests", "Fixtures", "osxphotos");
    try
    {
      NamesAreReadFromTheRealRecords(fixtures);
      ANameBothSourcesHaveIsOnePlaceAndTheOrderChoosesTheRest(fixtures);
      APhotoNamedFromItsMetadataKeepsOneHierarchy(fixtures);
      ACountryWithoutACodeThatTheAppDoesNotNameTheSameKeepsApplesName(fixtures);
      ThePositionStaysTheGpsAndAUsersPlaceWins(fixtures);
      APhotoWithoutPositionShowsTheNamesWithTheirSource(fixtures);
      FilePlaceNamesMergeWithTheAppAndKeepLocalAndFeatureApart(fixtures);
      AppleWaterNeverPromotesAheadOfLandAndGenericDistrictYieldsToAppSpot(fixtures);
      await TheDefaultOrderIsBackedByTheRealPhotosAsync(fixtures);
    }
    finally
    {
      PlacesTestLibrary.DeleteFixtureWorld();
    }

    Console.WriteLine("Apple place name tests passed.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private static JsonObject Real(string fixtures, string file) =>
      JsonNode.Parse(File.ReadAllText(Path.Combine(fixtures, file + ".osxphotos.json")))!.AsObject();

  private static ApplePlaceNames? NamesOf(JsonObject record) =>
      ApplePlaceNames.Read(record["place"]?.ToJsonString(), record["search_info"]?.ToJsonString());

  private static void NamesAreReadFromTheRealRecords(string fixtures)
  {
    var london = NamesOf(Real(fixtures, "real-27.0/IMG_0002_St_James_Park.jpg"))!;
    Require(london is { Country: "United Kingdom", CountryCode: "GB", Region: "England", City: "London", District: "City of Westminster" }
            && london.Spot is { Name: "St. James's Park", Kind: "area" } && london.Address!.StartsWith("St. James's Park, The Cake House", StringComparison.Ordinal),
        $"A real record gives country, region, city, district, the spot and the address text as Apple Photos writes them: {london}.");
    Require(london.Features.Count == 1, "Apple lists the park twice (area of interest and place name): it is one spot.");

    // Apple writes the state as an abbreviation in the address (SA); the region name is the second entry of the city's names.
    var adelaide = NamesOf(Real(fixtures, "real-26.1/IMG_4547.jpg"))!;
    Require(adelaide.Region == "South Australia" && adelaide.City == "Adelaide" && adelaide.District == "Central Ward"
            && adelaide.Spot is { Kind: "water", Name: "River Torrens/Karrawirra Parri" },
        $"An abbreviated state is read as its name, and water is a spot of kind water: {adelaide}.");
    var water27 = NamesOf(Real(fixtures, "real-27.0/IMG_4547.jpg"))!;
    Require(water27.Features.Count == 1 && water27.Features[0].Kind == "water", "Apple's place names list the river too: it is water once, not a place.");

    // The record without search_info (the 26.1 library has none) still gives the names of its place.
    Require(NamesOf(Real(fixtures, "real-26.1/St_James_Park.jpg"))!.City == "London", "A record without search_info gives the names of its place.");
    Require(NamesOf(Real(fixtures, "real-26.1/wedding.jpg")) is null, "A record with an empty place has no names.");
  }

  /// <summary>A record with Norwegian names for the fixture library's town, made from a real record's shape (no real record is in Norway).</summary>
  private static JsonObject Oslo(JsonObject realRecord, string region = "Testregion", string district = "Grünerløkka")
  {
    var record = (JsonObject)realRecord.DeepClone();
    record["place"] = JsonNode.Parse($$$"""
        {"name":"{{{district}}}, Oslo, {{{region}}}, Norge","country_code":"NO","ishome":false,
         "address":{"city":"Oslo","country":"Norge","iso_country_code":"NO","state_province":"{{{region}}}","sub_locality":"{{{district}}}","street":"Storgata"},
         "address_str":"Storgata 5, Oslo","names":{"area_of_interest":[],"body_of_water":[],"city":["Oslo"],"country":["Norge"]}}
        """);
    record["search_info"] = JsonNode.Parse("""{"venues":[],"landmarks":[],"place_names":[],"neighborhoods":[],"streets":[],"bodies_of_water":[],"areas_of_interest":[],"city":"Oslo","state":"","country":"Norge"}""");
    return record;
  }

  private static void AddRecord(PlacesTestLibrary library, string minnexItemId, JsonObject record)
  {
    var row = ApplePhotosRecords.Of(JsonDocument.Parse(record.ToJsonString()).RootElement) ?? throw new InvalidOperationException("The record names no photo.");
    library.Execute(
        """
        INSERT INTO apple_photos_records (revision_id, apple_uuid, original_filename, hidden, burst_picked, burst_default_pick, favorite, record)
        VALUES ((SELECT shown_revision_id FROM minnex_items WHERE id = $item), $uuid, $name, 0, 0, 0, 0, $record)
        ON CONFLICT(revision_id) DO UPDATE SET record = excluded.record;
        """,
        ("$item", minnexItemId),
        ("$uuid", row.AppleUuid),
        ("$name", row.OriginalFilename),
        ("$record", row.Record));
  }

  private static JsonElement Part(PlacesTestLibrary library, string id)
  {
    using var connection = library.Open();
    using var stream = new MemoryStream();
    using (var writer = new Utf8JsonWriter(stream))
    {
      new PlaceDetailPart().Write(writer, connection, id, CancellationToken.None);
    }

    return JsonDocument.Parse(stream.ToArray()).RootElement.Clone();
  }

  private static string PlaceOf(PlacesTestLibrary library, string item) =>
      library.Scalar<string>("SELECT place_id FROM item_places WHERE minnex_item_id = $id;", ("$id", item));

  private static string NameOf(PlacesTestLibrary library, string item) =>
      library.Scalar<string>("SELECT record.name FROM item_places AS place JOIN places AS record ON record.id = place.place_id WHERE place.minnex_item_id = $id;", ("$id", item));

  private static JsonNode SourcesOf(PlacesTestLibrary library, string item) =>
      JsonNode.Parse(library.Scalar<string>("SELECT name_sources FROM item_places WHERE minnex_item_id = $id;", ("$id", item)))!;

  private static void ACountryWithoutACodeThatTheAppDoesNotNameTheSameKeepsApplesName(string fixtures)
  {
    using var library = new PlacesTestLibrary();
    var item = library.AddItem("2021-05-17T14:01:00", Town.Lat, Town.Lon);
    var record = Oslo(Real(fixtures, "real-26.1/St_James_Park.jpg"));
    record["place"]!["country_code"] = null;
    record["place"]!["address"]!["iso_country_code"] = null;
    record["place"]!["address"]!["country"] = "Storbritannia";
    AddRecord(library, item, record);
    library.Name(item);
    Require(SourcesOf(library, item)["country"]!.GetValue<string>() == "apple", "A country Apple names without a code, that the app does not spell the same, is Apple's with the names first.");

    var none = library.AddItem("2021-05-17T14:02:00", Town.Lat, Town.Lon);
    var noCountry = Oslo(Real(fixtures, "real-26.1/St_James_Park.jpg"));
    noCountry["place"]!["country_code"] = null;
    noCountry["place"]!["address"]!["iso_country_code"] = null;
    noCountry["place"]!["address"]!["country"] = null;
    noCountry["place"]!["names"]!["country"] = new JsonArray();
    noCountry["search_info"]!["country"] = "";
    AddRecord(library, none, noCountry);
    library.Name(none);
    Require(SourcesOf(library, none)["country"]!.GetValue<string>() == "app", "Names that name no country leave the app's country.");
  }

  private static void ANameBothSourcesHaveIsOnePlaceAndTheOrderChoosesTheRest(string fixtures)
  {
    using var library = new PlacesTestLibrary();
    var plain = library.AddItem("2021-05-17T14:00:00", Town.Lat, Town.Lon);
    var item = library.AddItem("2021-05-17T14:01:00", Town.Lat, Town.Lon);
    AddRecord(library, item, Oslo(Real(fixtures, "real-26.1/St_James_Park.jpg")));
    library.Name(plain, item);

    Require(NameOf(library, plain) == "Sentrum, Oslo", $"A photo without Apple's names is named by the app: {NameOf(library, plain)}.");
    Require(NameOf(library, item) == "Grünerløkka, Oslo", $"By default the names of the photo's metadata come first: {NameOf(library, item)}.");
    var sources = SourcesOf(library, item);
    Require(sources["local"]!.GetValue<string>() == "apple" && sources["town"]!.GetValue<string>() == "apple" && sources["county"]!.GetValue<string>() == "apple"
            && sources["address"]!.GetValue<string>() == "apple",
        $"Each name says where it came from: {sources}.");
    Require(sources["country"]!.GetValue<string>() == "app", "The country Apple spells Norge is the app's Norway: one country has one name, so the app is its source.");
    Require(library.Scalar<string>("SELECT address FROM item_places WHERE minnex_item_id = $id;", ("$id", item)) == "Storgata 5, Oslo", "The address is Apple's.");

    // Oslo is one place whichever source names it: both photos sit under the same town row.
    Require(library.Scalar<string>("SELECT parent_id FROM places WHERE id = $id;", ("$id", PlaceOf(library, item))) == library.Scalar<string>("SELECT parent_id FROM places WHERE id = $id;", ("$id", PlaceOf(library, plain)))
            && library.Scalar<long>("SELECT COUNT(*) FROM places WHERE level = 'town' AND label = 'Oslo';") == 1,
        "A name both sources have is one town, not two.");

    // The app's names first: its local place names it, and Apple fills only what the app has no name for.
    var set = library.Run("settings.set", new { key = "places.names", value = "app" }, surface: "settings");
    Require(set.Derivations.Contains("place_name") && set.Derivations.Contains("trips"), $"The setting queues the names again with what tells them: {string.Join(", ", set.Derivations)}.");
    library.Changes.Clear();
    library.Name(plain, item);
    Require(NameOf(library, item) == "Sentrum, Oslo" && SourcesOf(library, item)["local"]!.GetValue<string>() == "app", $"With the app first its local place names it: {NameOf(library, item)}.");
    Require(library.Scalar<string>("SELECT address FROM item_places WHERE minnex_item_id = $id;", ("$id", item)) == "Storgata 5", "With the app first its register address comes first.");
    Require(library.Changes.Items.Contains(item) && !library.Changes.Items.Contains(plain), "Only the photo that has names of its own is named again.");

    library.Changes.Clear();
    library.Name(plain, item);
    Require(!library.Changes.Published.Any(), "A photo whose names and order did not change is not named again.");

    library.Run("settings.set", new { key = "places.names", value = "metadata" }, surface: "settings");
    library.Name(item);
    Require(NameOf(library, item) == "Grünerløkka, Oslo", "Switching back names it from the metadata again.");
  }

  private static void APhotoNamedFromItsMetadataKeepsOneHierarchy(string fixtures)
  {
    using var library = new PlacesTestLibrary();
    // The real record of St James's Park at its real position: the fixture geodata has no map there, so the names are Apple's alone.
    var real = Real(fixtures, "real-27.0/IMG_0002_St_James_Park.jpg");
    var lat = real["latitude"]!.GetValue<double>();
    var lon = real["longitude"]!.GetValue<double>();
    var item = library.AddItem("2019-04-15T14:40:24", lat, lon);
    AddRecord(library, item, real);
    // A second photo of the same real record with another region: its own region under the same country.
    var other = library.AddItem("2019-04-15T14:50:24", lat + 0.001, lon);
    var greater = (JsonObject)real.DeepClone();
    greater["place"]!["address"]!["state_province"] = "Greater London";
    AddRecord(library, other, greater);
    library.Name(item, other);

    Require(library.Scalar<long>("SELECT COUNT(*) FROM places WHERE country_code = 'GB';") == 7,
        $"Two photos: one country, two regions, a city under each and a park under each: {string.Join("; ", library.Rows("SELECT id, level, label FROM places WHERE country_code = 'GB' ORDER BY id;"))}.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM places WHERE parent_id IS NULL AND level NOT IN ('country', 'unnamed_area');") == 0
            && library.Scalar<long>("SELECT COUNT(*) FROM places AS child LEFT JOIN places AS parent ON parent.id = child.parent_id WHERE child.parent_id IS NOT NULL AND parent.id IS NULL;") == 0,
        "Every place has a parent that is a place of the same table: one tree.");
    var park = PlaceOf(library, item);
    Require(library.Scalar<string>("SELECT level FROM places WHERE id = $id;", ("$id", park)) == "local"
            && library.Scalar<string>("SELECT level FROM places WHERE id = (SELECT parent_id FROM places WHERE id = $id);", ("$id", park)) == "town",
        "The park sits under its city.");
    Require(NameOf(library, item) == "St. James's Park, London", $"The place's name is Apple's park and city: {NameOf(library, item)}.");
    var detail = Part(library, item);
    Require(detail.GetProperty("place").GetProperty("county").GetString() == "England" && detail.GetProperty("nameSources").GetProperty("local").GetString() == "apple"
            && detail.GetProperty("apple").GetProperty("source").GetString() == "Apple Photos" && detail.GetProperty("feature").GetProperty("name").GetString() == "St. James's Park",
        $"The photo's place part tells the hierarchy, each name's source and Apple's record: {detail}.");

    // The Places filter reads the same rows.
    using var connection = library.Open();
    Require(PlaceTree.Load(connection, [park]).Find(park) is { Level: "local" }, "The Places filter finds the place.");
  }

  private static void ThePositionStaysTheGpsAndAUsersPlaceWins(string fixtures)
  {
    using var library = new PlacesTestLibrary();
    var item = library.AddItem("2021-05-17T14:01:00", Farmland.Lat, Farmland.Lon);
    AddRecord(library, item, Oslo(Real(fixtures, "real-26.1/St_James_Park.jpg")));
    library.Name(item);
    Require(Math.Abs(library.Scalar<double>("SELECT latitude FROM item_places WHERE minnex_item_id = $id;", ("$id", item)) - Farmland.Lat) < 1e-9
            && library.Scalar<string>("SELECT place_source FROM item_places WHERE minnex_item_id = $id;", ("$id", item)) == "gps",
        "Apple's names do not move the photo: its own GPS is what places it.");

    var chosen = library.AddItem("2021-05-17T14:05:00", Town.Lat, Town.Lon);
    AddRecord(library, chosen, Oslo(Real(fixtures, "real-26.1/St_James_Park.jpg")));
    var spotId = library.Run("setPlace", new { location = new { lat = Town.Lat, lon = Town.Lon }, name = "Our spot" }, [chosen]).Created["userPlaceId"]!.GetValue<string>();
    library.Name(chosen);
    Require(PlaceOf(library, chosen) == spotId
            && library.Scalar<string>("SELECT COALESCE(name_sources, 'none') FROM item_places WHERE minnex_item_id = $id;", ("$id", chosen)) == "none",
        "A place the person chose is theirs: Apple's names do not rename it.");
  }

  private static void APhotoWithoutPositionShowsTheNamesWithTheirSource(string fixtures)
  {
    using var library = new PlacesTestLibrary();
    // The real record of St James's Park with its coordinates taken out: Apple's names without a position (no real record has that).
    var real = Real(fixtures, "real-26.1/St_James_Park.jpg");
    real["latitude"] = null;
    real["longitude"] = null;
    var item = library.AddItem("2019-04-15T14:40:24");
    AddRecord(library, item, real);
    library.Name(item);
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_places WHERE minnex_item_id = $id;", ("$id", item)) == 0, "Names give no position: the photo has no row on the map.");
    var detail = Part(library, item);
    Require(detail.GetProperty("state").GetString() == "no_location"
            && detail.GetProperty("apple").GetProperty("text").GetString() == "St James's Park, London, England, United Kingdom"
            && detail.GetProperty("apple").GetProperty("source").GetString() == "Apple Photos",
        $"The place text of a photo without a position is Apple's, with its source: {detail}.");
  }

  private static void AddFilePlaceNames(PlacesTestLibrary library, string minnexItemId, FilePlaceNames names)
  {
    var revision = library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = $item;", ("$item", minnexItemId));
    using var connection = library.Open();
    using var command = connection.CreateCommand();
    FilePlaceNames.Replace(command, revision, names);
  }

  private static void FilePlaceNamesMergeWithTheAppAndKeepLocalAndFeatureApart(string fixtures)
  {
    Require(PlaceNameSource.Words(PlaceNameSource.File) == "The photo's file", "The photo's file has its own source words.");

    using var library = new PlacesTestLibrary();
    var townFile = library.AddItem("2021-05-17T14:00:00", Town.Lat, Town.Lon);
    AddFilePlaceNames(library, townFile, new FilePlaceNames("Norway", "NO", "Oslo", "Oslo", "Grünerløkka", null));
    library.Name(townFile);

    Require(NameOf(library, townFile) == "Grünerløkka, Oslo", $"File names at Town should name it Grünerløkka, Oslo: {NameOf(library, townFile)}.");
    var townSources = SourcesOf(library, townFile);
    Require(townSources["country"]!.GetValue<string>() == "file"
            && townSources["town"]!.GetValue<string>() == "file"
            && townSources["local"]!.GetValue<string>() == "file",
        $"name_sources holds 'file' for levels the file names and spells as the app does: {townSources}.");
    Require(library.Scalar<string>("SELECT place_how FROM item_places WHERE minnex_item_id = $id;", ("$id", townFile)) == "file",
        "place_how for a file-named local place is 'file'.");

    // A file with both a local place and a feature keeps the local place as local and the feature as feature with kind 'place';
    // an Apple record with the same names uses the spot as the local place, as today.
    var withFeature = library.AddItem("2021-05-17T14:05:00", Town.Lat, Town.Lon);
    AddFilePlaceNames(library, withFeature, new FilePlaceNames("Norway", "NO", "Oslo", "Oslo", "Grünerløkka", "Akerselva"));
    var appleSame = library.AddItem("2021-05-17T14:06:00", Town.Lat, Town.Lon);
    var appleRecord = Oslo(Real(fixtures, "real-26.1/St_James_Park.jpg"), region: "Oslo", district: "Grünerløkka");
    appleRecord["search_info"]!["place_names"] = new JsonArray("Akerselva");
    AddRecord(library, appleSame, appleRecord);
    library.Name(withFeature, appleSame);

    Require(NameOf(library, withFeature) == "Grünerløkka, Oslo",
        $"A file's local place stays Grünerløkka even when it has a feature: {NameOf(library, withFeature)}.");
    Require(library.Scalar<string>("SELECT feature_name || '|' || feature_kind FROM item_places WHERE minnex_item_id = $id;", ("$id", withFeature)) == "Akerselva|place"
            && SourcesOf(library, withFeature)["feature"]!.GetValue<string>() == "file",
        "A file's feature stays Akerselva with kind 'place' and source 'file'.");
    Require(NameOf(library, appleSame) == "Akerselva, Oslo",
        $"An Apple record with the same names still uses the spot as local place: {NameOf(library, appleSame)}.");

    // A feature the app's geodata names the same at the position keeps the app's feature_kind and source 'file'.
    var mountainApp = library.AddItem("2021-05-17T14:10:00", GeodataTests.Mountain.Lat, GeodataTests.Mountain.Lon);
    var mountainFile = library.AddItem("2021-05-17T14:11:00", GeodataTests.Mountain.Lat, GeodataTests.Mountain.Lon);
    library.Name(mountainApp);
    var appFeatureName = library.Scalar<string>("SELECT feature_name FROM item_places WHERE minnex_item_id = $id;", ("$id", mountainApp));
    var appFeatureKind = library.Scalar<string>("SELECT feature_kind FROM item_places WHERE minnex_item_id = $id;", ("$id", mountainApp));
    Require(appFeatureName == "Høgtoppen" && appFeatureKind != "place",
        $"Fixture geodata at Mountain names Høgtoppen with its own kind: {appFeatureName}/{appFeatureKind}.");
    AddFilePlaceNames(library, mountainFile, new FilePlaceNames("Norway", "NO", "Testfylke", "Fjellkommune", null, "Høgtoppen"));
    library.Name(mountainFile);
    Require(library.Scalar<string>("SELECT feature_name || '|' || feature_kind FROM item_places WHERE minnex_item_id = $id;", ("$id", mountainFile)) == $"{appFeatureName}|{appFeatureKind}"
            && SourcesOf(library, mountainFile)["feature"]!.GetValue<string>() == "file",
        "A file feature matching the app's geodata feature keeps the app's feature_kind with source 'file'.");

    // Both Apple Photos record and file place names: Apple wins.
    var both = library.AddItem("2021-05-17T14:15:00", Town.Lat, Town.Lon);
    AddRecord(library, both, Oslo(Real(fixtures, "real-26.1/St_James_Park.jpg"), region: "Testregion", district: "AppleDistrict"));
    AddFilePlaceNames(library, both, new FilePlaceNames("Norway", "NO", "Oslo", "Oslo", "FileDistrict", "FileFeature"));
    library.Name(both);
    Require(NameOf(library, both) == "AppleDistrict, Oslo" && SourcesOf(library, both)["local"]!.GetValue<string>() == "apple",
        $"When both an Apple record and file names exist, Apple names win: {NameOf(library, both)} / {SourcesOf(library, both)}.");

    // User's chosen place ignores file names.
    var chosen = library.AddItem("2021-05-17T14:20:00", Town.Lat, Town.Lon);
    AddFilePlaceNames(library, chosen, new FilePlaceNames("Norway", "NO", "Oslo", "Oslo", "Grünerløkka", "Akerselva"));
    var spotId = library.Run("setPlace", new { location = new { lat = Town.Lat, lon = Town.Lon }, name = "Our spot" }, [chosen]).Created["userPlaceId"]!.GetValue<string>();
    library.Name(chosen);
    Require(PlaceOf(library, chosen) == spotId
            && library.Scalar<string>("SELECT COALESCE(name_sources, 'none') FROM item_places WHERE minnex_item_id = $id;", ("$id", chosen)) == "none",
        "A user's chosen place does not use file names.");

    // Setting places.names to 'app' puts app names first, then switching back restores file names.
    library.Run("settings.set", new { key = "places.names", value = "app" }, surface: "settings");
    library.Name(townFile);
    Require(NameOf(library, townFile) == "Sentrum, Oslo" && SourcesOf(library, townFile)["local"]!.GetValue<string>() == "app",
        $"With places.names = app, the app's names come first: {NameOf(library, townFile)} / {SourcesOf(library, townFile)}.");

    library.Run("settings.set", new { key = "places.names", value = "metadata" }, surface: "settings");
    library.Name(townFile);
    Require(NameOf(library, townFile) == "Grünerløkka, Oslo" && SourcesOf(library, townFile)["local"]!.GetValue<string>() == "file",
        $"Switching places.names back to metadata restores file names: {NameOf(library, townFile)}.");
  }

  private static void AppleWaterNeverPromotesAheadOfLandAndGenericDistrictYieldsToAppSpot(string fixtures)
  {
    // Apple water never promotes into LocalName ahead of land District.
    var adelaide = NamesOf(Real(fixtures, "real-27.0/IMG_4547.jpg"))!;
    Require(adelaide.District == "Central Ward" && adelaide.WaterSpot is { Kind: "water" } && adelaide.LocalName == "Central Ward",
        $"Apple water must not promote ahead of land District: LocalName={adelaide.LocalName}.");

    using var library = new PlacesTestLibrary();

    // Apple water with no land District never overwrites the app's land-based Local name.
    var waterOnlyItem = library.AddItem("2021-05-17T15:00:00", Town.Lat, Town.Lon);
    var waterOnly = Oslo(Real(fixtures, "real-26.1/St_James_Park.jpg"));
    waterOnly["place"]!["address"]!["sub_locality"] = null;
    waterOnly["place"]!["names"]!["body_of_water"] = new JsonArray("Oslofjorden");
    AddRecord(library, waterOnlyItem, waterOnly);
    library.Name(waterOnlyItem);
    Require(NameOf(library, waterOnlyItem) == "Sentrum, Oslo" && SourcesOf(library, waterOnlyItem)["local"]!.GetValue<string>() == "app",
        $"Apple water without a land district must not overwrite the app's land local name: {NameOf(library, waterOnlyItem)}.");
    Require(library.Scalar<string>("SELECT feature_name || '|' || feature_kind FROM item_places WHERE minnex_item_id = $id;", ("$id", waterOnlyItem)) == "Oslofjorden|water",
        "Apple water remains available as a secondary feature when the app has none.");

    // Generic Apple District (no Apple land POI) does NOT overwrite a specific outdoor SpotReach peak found by the app.
    var peakItem = library.AddItem("2021-05-17T15:05:00", GeodataTests.Mountain.Lat, GeodataTests.Mountain.Lon);
    var genericDistrict = Oslo(Real(fixtures, "real-26.1/St_James_Park.jpg"), region: "Testfylke", district: "Østbygd");
    genericDistrict["place"]!["address"]!["city"] = "Fjellkommune";
    genericDistrict["place"]!["names"]!["city"] = new JsonArray("Fjellkommune");
    genericDistrict["place"]!["names"]!["body_of_water"] = new JsonArray("Nordfjorden");
    AddRecord(library, peakItem, genericDistrict);
    library.Name(peakItem);
    Require(NameOf(library, peakItem) == "Høgtoppen, Fjellkommune" && SourcesOf(library, peakItem)["local"]!.GetValue<string>() == "app",
        $"A generic Apple district must not overwrite a specific outdoor spot found by the app: {NameOf(library, peakItem)}.");
    Require(library.Scalar<string>("SELECT feature_name || '|' || feature_kind FROM item_places WHERE minnex_item_id = $id;", ("$id", peakItem)) == "Høgtoppen|peak"
            && SourcesOf(library, peakItem)["feature"]!.GetValue<string>() == "app",
        "App's outdoor land feature must not be replaced by Apple's secondary water feature.");

    // Negative: when Apple HAS an explicit land POI (landmark/venue/area) under metadata-first, Apple's POI still wins.
    var poiPeakItem = library.AddItem("2021-05-17T15:10:00", GeodataTests.Mountain.Lat, GeodataTests.Mountain.Lon);
    var explicitPoi = (JsonObject)genericDistrict.DeepClone();
    explicitPoi["search_info"]!["landmarks"] = new JsonArray("Fjellhytta");
    AddRecord(library, poiPeakItem, explicitPoi);
    library.Name(poiPeakItem);
    Require(NameOf(library, poiPeakItem) == "Fjellhytta, Fjellkommune" && SourcesOf(library, poiPeakItem)["local"]!.GetValue<string>() == "apple",
        $"An explicit Apple landmark POI still wins with metadata-first order: {NameOf(library, poiPeakItem)}.");
  }

  private static async Task TheDefaultOrderIsBackedByTheRealPhotosAsync(string fixtures)
  {
    var packs = Environment.GetEnvironmentVariable("MINNEX_PACKS_DIR");
    var list = packs is null ? null : Path.Combine(packs, "packs.json");
    if (list is null || !File.Exists(list))
    {
      Console.WriteLine("  Skipped the comparison on the real map: no MINNEX_PACKS_DIR with the region and world map packs.");
      return;
    }

    var installed = JsonDocument.Parse(File.ReadAllText(list)).RootElement.GetProperty("packs").EnumerateObject()
        .ToDictionary(pack => pack.Name, pack => Path.Combine(packs!, pack.Value.GetProperty("folder").GetString()!), StringComparer.Ordinal);
    if (!new[] { "places-regions", "map-world-z8" }.All(installed.ContainsKey))
    {
      Console.WriteLine("  Skipped the comparison on the real map: the region and world map packs are not installed.");
      return;
    }

    // The app's own names from the real offline map packs (no Norwegian registers: these photos are in England and Australia).
    var folders = new GeodataFolders(null, null, null, installed["places-regions"], installed.GetValueOrDefault("places-time-zones"), [installed["map-world-z8"]], installed.GetValueOrDefault("map-assets"));
    using var geodata = new GeodataService(new GeodataOptions(() => folders, Path.Combine(Path.GetTempPath(), "minnex.photos", "apple-names-index")));
    var namer = await geodata.Namer;
    var london = Real(fixtures, "real-27.0/IMG_0002_St_James_Park.jpg");
    var adelaide = Real(fixtures, "real-27.0/IMG_4547.jpg");

    // What each order gives, against Apple's own record of the photo (place.name and its fields).
    // St James's Park, London: the app's map names the borough "Westminster" as the region and has no city or local place, so on its
    // own it says only "Westminster". Metadata first matches the record in country, region, city and park. App first keeps
    // "Westminster" as the region (a borough of London, not its region) and takes city and park from Apple. For these photos metadata
    // first is better: Apple's names are finer and agree with what the person's own device wrote. The app's names know more where its
    // registers hold addresses and outdoor names Apple lacks (Norway): there it fills what Apple has no name for, and the
    // setting can put it first.
    var app = namer.Name(london["latitude"]!.GetValue<double>(), london["longitude"]!.GetValue<double>())!;
    var apple = NamesOf(london)!;
    Require(app.Town is null && app.Local is null && app.Name == "Westminster", $"The app's own name for the park on the real map: {app.Name}.");
    var metadataFirst = PlaceNameMerge.Merge(app, apple, true)!.Value;
    var appFirst = PlaceNameMerge.Merge(app, apple, false)!.Value;
    Require(metadataFirst.Naming is { Local: "St. James's Park", Town: "London", County: "England", Country: "United Kingdom" } && metadataFirst.Naming.Name == "St. James's Park, London",
        $"Metadata first matches the record in country, region, city and park: {metadataFirst.Naming}.");
    Require(appFirst.Naming is { Town: "London", County: "Westminster" } && appFirst.Naming.Name == "St. James's Park, London",
        $"App first keeps the app's own region where Apple's is better: {appFirst.Naming.County}.");
    Require(metadataFirst.Naming.County == apple.Region && appFirst.Naming.County != apple.Region, "Metadata first is the order that matches the record's region.");

    // The river in Adelaide: both sources agree on the region; Apple adds the city and land district while keeping the river as water feature.
    var adelaideApp = namer.Name(adelaide["latitude"]!.GetValue<double>(), adelaide["longitude"]!.GetValue<double>())!;
    var adelaideApple = NamesOf(adelaide)!;
    var adelaideMetadata = PlaceNameMerge.Merge(adelaideApp, adelaideApple, true)!.Value.Naming;
    var adelaideAppFirst = PlaceNameMerge.Merge(adelaideApp, adelaideApple, false)!.Value.Naming;
    Require(adelaideApp.Name == "South Australia" && adelaideMetadata.Name == "Central Ward, Adelaide" && adelaideAppFirst.Name == adelaideMetadata.Name
            && adelaideMetadata.Feature is { Name: "Karrawirra Parri / River Torrens", Kind: "water" }
            && adelaideMetadata.County == adelaideApple.Region && adelaideMetadata.Country == "Australia",
        $"The app alone names the region only; with Apple's names the photo keeps the land district ahead of water: {adelaideApp.Name} / {adelaideMetadata.Name}.");
  }
}
