using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Minnex.Photos.Sidecar;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using static GeodataTestSupport;

/// <summary>
/// Offline places and geodata: map archives and vector tile labels, the address register, the
/// place-name register, the marked routes, the basemap, naming a position in Norway and abroad,
/// and the geodata routes. Every test runs on a small fixture world written to a temporary folder.
/// </summary>
internal static class GeodataTests
{
  // Norway: one test county covering 59–61° N, 9–12° E.
  internal static readonly (double Lat, double Lon) Town = (60.0, 10.0);
  internal static readonly (double Lat, double Lon) Suburb = (60.05, 10.0);
  private static readonly (double Lat, double Lon) Peninsula = (60.10, 10.30);
  internal static readonly (double Lat, double Lon) Farmland = (60.20, 10.0);
  internal static readonly (double Lat, double Lon) Hillside = (60.30, 10.0);
  internal static readonly (double Lat, double Lon) Mountain = (60.40, 10.0);
  private static readonly (double Lat, double Lon) Lake = (60.50, 10.0);
  internal static readonly (double Lat, double Lon) Lonely = (60.60, 10.0);
  private static readonly (double Lat, double Lon) Pasture = (60.75, 10.0);
  private static readonly (double Lat, double Lon) Harbour = (60.995, 10.5);

  // Abroad: one Greek test region covering 37–38.5° N, 23–24.5° E, and a second region to its east.
  internal static readonly (double Lat, double Lon) Beach = (37.5, 23.5);
  private static readonly (double Lat, double Lon) Park = (37.8, 23.8);
  private static readonly (double Lat, double Lon) Hamlet = (38.1, 23.2);
  private static readonly (double Lat, double Lon) City = (37.2, 24.2);
  private static readonly (double Lat, double Lon) Viewpoint = (37.35, 23.3);
  private static readonly (double Lat, double Lon) Museum = (37.65, 23.1);
  private static readonly (double Lat, double Lon) Islet = (38.3, 23.9);
  private static readonly (double Lat, double Lon) Border = (37.9, 24.49);

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  public static async Task RunAsync()
  {
    ComputesPmTilesIdsAndTiles();
    DecodesVectorTilePointsOnly();
    MalformedLabelTilesGiveNoLabels();
    GreekNamesAndLatinText();
    var root = WriteFixtureWorld();
    var indexRoot = TempDirectory("geodata-index");
    try
    {
      using var geodata = new GeodataService(new GeodataOptions(() => TestGeodata.AllIn(root), indexRoot));
      await geodata.Namer;
      await ARunWithoutAnAnswerKnowsNoGeodataAsync(Path.Combine(indexRoot, "no-answer"));
      var addresses = (await geodata.Addresses)!;
      var names = (await geodata.PlaceNames)!;
      var namer = await geodata.Namer;
      AddressRegisterAnswersNearInViewAndSearch(addresses);
      AddressIndexRoundTripsAndRebuildsWhenTheSourceChanges(root, indexRoot);
      PlaceNamesKeepMainNamesKindsAndMunicipalities(names);
      RegionsRoundTripThroughTheirIndex(root, indexRoot);
      NamesPositionsInNorway(namer);
      NamesPositionsAbroad(namer);
      NamesUnnamedAreasAndRejectsNonPositions(namer);
      CoalescesByRoundedPosition(namer);
      TrailsInView((await geodata.Trails)!);
      BuildsBasemapFromCountryOutlinesAndShapefiles(root);
      ListsArchivesAndResolvesOnlyMapFiles(geodata);
      await ServesGeodataRoutesAsync(geodata);
    }
    finally
    {
      Directory.Delete(root, recursive: true);
      Directory.Delete(indexRoot, recursive: true);
    }
  }

  private static void ComputesPmTilesIdsAndTiles()
  {
    // Known answers of the PMTiles specification's Hilbert tile ids.
    Require(PmTilesArchive.TileId(0, 0, 0) == 0, "z0 is tile id 0.");
    Require(PmTilesArchive.TileId(1, 0, 0) == 1 && PmTilesArchive.TileId(1, 0, 1) == 2 && PmTilesArchive.TileId(1, 1, 1) == 3 && PmTilesArchive.TileId(1, 1, 0) == 4, "z1 tiles follow the Hilbert curve.");
    Require(PmTilesArchive.TileId(2, 0, 0) == 5, "z2 starts after the 5 tiles of z0 and z1.");
    Require(PmTilesArchive.TileId(12, 3423, 1763) == 19_078_479, "z12/3423/1763 is tile id 19078479.");
    Require(PmTilesArchive.TileOf(0, 0, 1) == (1, 1) && PmTilesArchive.TileOf(85, -180, 3) == (0, 0) && PmTilesArchive.TileOf(-89, 180, 2) == (3, 3), "Positions map to Web Mercator tiles, clamped to the grid.");

    var directory = TempDirectory("pmtiles");
    try
    {
      var tiles = new Dictionary<(int, int, int), byte[]>
      {
        [(0, 0, 0)] = [1, 2, 3],
        [(3, 4, 2)] = Encoding.UTF8.GetBytes("four-two"),
        [(3, 5, 2)] = Encoding.UTF8.GetBytes("five-two"),
      };
      foreach (var leaf in new[] { false, true })
      {
        var path = Path.Combine(directory, $"t{leaf}.pmtiles");
        WritePmTiles(path, tiles, 0, 3, (-10, -20, 30, 40), leafDirectory: leaf, metadata: """{"attribution":"Fixture map"}""");
        using var archive = PmTilesArchive.Open(path);
        Require(archive.Header.MinZoom == 0 && archive.Header.MaxZoom == 3 && archive.Header.TileType == PmTilesHeader.TileTypeVector, "The header gives zooms and tile type.");
        Require(archive.Header.MinLon == -10 && archive.Header.MaxLat == 40 && archive.Header.Contains(0, 0) && !archive.Header.Contains(41, 0), "The header gives the bounds.");
        Require(archive.ReadTileDecompressed(0, 0, 0) is [1, 2, 3], $"The z0 tile reads back (leaf directory {leaf}).");
        Require(Encoding.UTF8.GetString(archive.ReadTileDecompressed(3, 5, 2)!) == "five-two", $"A z3 tile reads back by its Hilbert id (leaf directory {leaf}).");
        Require(archive.ReadTile(3, 4, 3) is null && archive.ReadTile(4, 0, 0) is null && archive.ReadTile(3, 8, 0) is null, "Missing, too deep and out-of-grid tiles are null.");
        Require(archive.ReadMetadata().Contains("Fixture map", StringComparison.Ordinal), "The metadata document reads back.");
      }

      File.WriteAllText(Path.Combine(directory, "not.pmtiles"), "not an archive at all, just text");
      Require(PmTilesArchive.TryReadHeader(Path.Combine(directory, "not.pmtiles")) is null, "A file without the PMTiles magic is not an archive.");
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  private static void DecodesVectorTilePointsOnly()
  {
    const int z = 14;
    var (x, y) = PmTilesArchive.TileOf(37.5, 23.5, z);
    var tile = VectorTile(z, x, y,
            ("places", [
                    Point(7, 37.5, 23.5, ("name", "Kato Chorio"), ("kind", "locality"), ("kind_detail", "village"), ("population", 1200L), ("name:de", "Unterdorf")),
                    Line(37.499, 23.499, 37.501, 23.501, ("name", "A road"), ("kind", "locality")),
            ]),
            ("roads", [Point(8, 37.5, 23.5, ("name", "Not read"), ("kind", "locality"))]),
            ("pois", [Point(9, 37.501, 23.502, ("name", "Paralia"), ("kind", "beach"), ("elevation", 2.5), ("open", true))]));
    var layers = new HashSet<string> { "places", "pois" };
    var all = VectorTilePoints.Read(tile, z, x, y, layers);
    Require(all.Count == 2, "Only point features of the chosen layers are read; lines and other layers are not.");
    var village = all.Single(p => p.Layer == "places");
    Require(village.Id == 7 && village.Text("name") == "Kato Chorio" && village.Properties["population"] is 1200L, "Ids, strings and integers decode.");
    Require(Math.Abs(village.Lat - 37.5) < 1e-4 && Math.Abs(village.Lon - 23.5) < 1e-4, $"The point decodes to its position (got {village.Lat}, {village.Lon}).");
    var beach = all.Single(p => p.Layer == "pois");
    Require(beach.Properties["elevation"] is 2.5 && beach.Properties["open"] is true, "Doubles and booleans decode.");
    var some = VectorTilePoints.Read(tile, z, x, y, layers, new HashSet<string> { "name", "kind" });
    Require(some.All(p => p.Properties.Keys.All(k => k is "name" or "kind")) && some.Count == 2, "Only the chosen properties are read.");
  }

  private static void MalformedLabelTilesGiveNoLabels()
  {
    const int z = MapLabels.LabelZoom;
    var (x, y) = PmTilesArchive.TileOf(37.5, 23.5, z);
    var directory = TempDirectory("labels");
    try
    {
      var path = Path.Combine(directory, "labels.pmtiles");
      WritePmTiles(path, new Dictionary<(int, int, int), byte[]>
      {
        // A layer whose length runs past the end of the tile.
        [(z, x, y)] = [0x1A, 0xFF, 0xFF, 0x03, 0x0A],
        [(z, x + 1, y)] = VectorTile(z, x + 1, y, ("places", [Point(1, 37.5, ((x + 1.5) * 360.0 / (1 << z)) - 180, ("name", "Next Door"), ("kind", "locality"), ("kind_detail", "village"))])),
      }, 0, z, (23, 37, 24, 38));
      using var labels = new MapLabels([PmTilesArchive.Open(path)]);
      for (var pass = 0; pass < 2; pass++)
      {
        var around = labels.Around(37.5, 23.5);
        Require(around.Count == 1 && around[0].Label.Name == "Next Door", $"A tile that cannot be decoded gives no labels; its neighbours still do (pass {pass + 1}).");
      }
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  private static void GreekNamesAndLatinText()
  {
    Require(PlaceText.GreekToLatin("Αγία Μαρίνα") == "Agia Marina", PlaceText.GreekToLatin("Αγία Μαρίνα"));
    Require(PlaceText.GreekToLatin("Μπενίτσες") == "Benitses", PlaceText.GreekToLatin("Μπενίτσες"));
    Require(PlaceText.GreekToLatin("Ντάφνη") == "Dafni" && PlaceText.GreekToLatin("Πάνω  Λεύκες") == "Pano  Leykes", "Digraphs, initial ντ and runs of spaces follow the transliteration.");
    Require(PlaceText.GreekToLatin("ΚΈΡΚΥΡΑ") == "Kerkyra", "Upper-case Greek transliterates through lower case.");
    Require(PlaceText.IsLatinText("Saint-Émilion (Gironde) 2/3 & Co.") && PlaceText.IsLatinText("Łódź"), "Latin letters, digits and common punctuation are Latin text.");
    Require(!PlaceText.IsLatinText("Αθήνα") && !PlaceText.IsLatinText("Kyiv – Київ") && !PlaceText.IsLatinText(""), "Other scripts and dashes other than '-' are not.");
    Require(PlaceText.LabelName("Αθήνα", "Athens", "Athína") == "Athens" && PlaceText.LabelName("Αθήνα", null, "Athína") == "Athína", "The English name, else the Latin name, stands for a name in another script.");
    Require(PlaceText.LabelName("Ύδρα", null, null) == "Ydra" && PlaceText.LabelName("東京", null, null) == "東京", "A Greek name without either is transliterated; other names stay.");
    Require(PlaceText.WordCase("ØVRE SANDVIKA-HAGEN") == "Øvre Sandvika-Hagen", "Local areas are title-cased at spaces and hyphens.");
    Require(AddressRegister.TitleCase("MO I RANA") == "Mo I Rana" && AddressRegister.TitleCase("NORD-ODAL") == "Nord-Odal" && AddressRegister.TitleCase("KRISTIANSUND N") == "Kristiansund N", "Register towns are title-cased after every non-letter.");
    Require(AddressRegister.HouseNumber("Storgata 5") == "5" && AddressRegister.HouseNumber("Storgata 12 B") == "12B" && AddressRegister.HouseNumber("Storgata 7c") == "7c", "House numbers are the trailing number and letter without spaces.");
    Require(AddressRegister.HouseNumber("Øvrabø, 124/1") == "1" && AddressRegister.HouseNumber("Torget") == string.Empty && AddressRegister.HouseNumber("Gate A") == string.Empty, "Texts without a trailing number have none.");
  }

  // ---------- the fixture world ----------

  internal static string WriteFixtureWorld()
  {
    var root = TempDirectory("geodata");
    Directory.CreateDirectory(Path.Combine(root, "addresses"));
    Directory.CreateDirectory(Path.Combine(root, "names"));
    Directory.CreateDirectory(Path.Combine(root, "trails"));
    Directory.CreateDirectory(Path.Combine(root, "assets", "fonts", "Noto Sans Regular"));

    var oslo = ("0301", "Oslo");
    var fjell = ("3001", "Fjellkommune");
    var vest = ("3002", "Vestkommune");
    FixtureAddress At((double Lat, double Lon) p, string text, (string Number, string Name) municipality, string postTown, string localArea = "", string localAreaNumber = "") =>
            new(p.Lat, p.Lon, text, "0155", postTown, municipality.Name, municipality.Number, municipality.Name == "Oslo" ? "Oslo" : string.Empty, localAreaNumber, localArea);
    var addresses = new List<FixtureAddress>
    {
      At(Town, "Storgata 5", oslo, "Oslo", "SENTRUM", "03010101"),
      At(East(Town.Lat, Town.Lon, 80), "Storgata 15", oslo, "Oslo", "SENTRUM", "03010101"),
      At(East(Town.Lat, Town.Lon, 200), "Storgata 55", oslo, "Oslo", "SENTRUM", "03010101"),
      At(North(Town.Lat, Town.Lon, 150), "Lilletorget 5", oslo, "Oslo", "SENTRUM", "03010101"),
      At(North(Town.Lat, Town.Lon, 400), "Storgateveien 5", oslo, "Oslo", "SENTRUM", "03010101"),
      At(Suburb, "Nordbyveien 12", fjell, "Nordby"),
      At(Peninsula, "Fjordgata 1", vest, "Vestkommune"),
      At(Farmland, "Gardsveien 2", fjell, "Fjellkommune"),
      At(Hillside, "Heiveien 3", fjell, "Fjellkommune", "ØVRE SANDVIKA-HAGEN", "30010204"),
      At(North(Mountain.Lat, Mountain.Lon, -500), "Fjellstua 1", fjell, "Fjellkommune"),
      At(Lonely, "Enslig vei 1", fjell, "Fjellkommune"),
      At(Harbour, "Havnegata 1", vest, "Vestkommune"),
    };
    File.WriteAllText(Path.Combine(root, "addresses", "matrikkelenAdresse.csv"), AddressCsv(addresses), new UTF8Encoding(false));

    const string county = "Testfylke";

    // The place-name register spells one municipality otherwise than the address register.
    const string fjellInRegister = "Várri - Fjellkommune";
    var places = new List<FixturePlace>
    {
      PlacePoint(101, "tettbebyggelse", "Østbyen", North(Peninsula.Lat, Peninsula.Lon, 300).Lat, Peninsula.Lon, "3003", "Østkommune", "39", county),
      PlacePoint(102, "gard", "Nedre Gard", Farmland.Lat, East(Farmland.Lat, Farmland.Lon, 300).Lon, "3001", fjellInRegister, "39", county),
      PlacePoint(103, "topp", "Høgtoppen", Mountain.Lat, East(Mountain.Lat, Mountain.Lon, 200).Lon, "3001", fjellInRegister, "39", county),
      PlaceArea(104, "vann", "Storvatnet", Lake.Lat - 0.01, Lake.Lon - 0.02, Lake.Lat + 0.01, Lake.Lon + 0.02, "3010", "Innlandkommune", "39", county),
      // A lake registered as a point is never an area.
      PlacePoint(105, "vann", "Punktvatnet", Hillside.Lat, East(Hillside.Lat, Hillside.Lon, 1_500).Lon, "3001", fjellInRegister, "39", county),
      // A main name in another language wins over a Norwegian side name; the first spelling holds.
      new(106, "grend", "Unused", [(Suburb.Lat + 0.3, Suburb.Lon + 0.5)], "3001", fjellInRegister, "39", county,
              Names: [("sidenavn", "norsk", ["Sidebygda"]), ("hovednavn", "nordsamisk", ["Oaivebygda", "Oaivebygda II"])]),
      // Out where no address reaches.
      PlacePoint(108, "seterStøl", "Fjellstølen", Pasture.Lat, Pasture.Lon, "3001", fjellInRegister, "39", county),
      // Roads are not kept.
      PlacePoint(107, "adressenavn", "Storgata", Town.Lat, Town.Lon, "0301", "Oslo", "03", "Oslo"),
    };
    File.WriteAllText(Path.Combine(root, "names", "stedsnavn.gml"), PlaceNamesGml(places), new UTF8Encoding(false));

    var routes = new List<FixtureRoute>
    {
      new("Fotrute", [(60.0, 10.0), (60.00002, 10.0), (60.001, 10.0), (60.002, 10.0)], ["Toppturen", "Ukjent", "Toppturen", "Rundt vannet"], "JA", "B"),
      new("Skiløype", [(60.2, 10.1), (60.25, 10.15)], ["Ukjent"], "NEI", ""),
      new("Sykkelrute", [(60.8, 11.8), (60.9, 11.9)], [], "JA", "R"),
      new("AnnenRute", [(62.5, 5.0), (62.6, 5.1)], ["Kystleden"], "NEI", "G"),
    };
    File.WriteAllText(Path.Combine(root, "trails", "turruter.gml"), RoutesGml(routes), new UTF8Encoding(false));

    File.WriteAllText(Path.Combine(root, "ne_10m_admin_1_fixture.geojson"), RegionsGeoJson(
            ("NOR-TEST", "Testregion", "NO", "Norway", 59, 9, 61, 12),
            ("GRC-TEST", "Test Attica", "GR", "Greece", 37, 23, 38.5, 24.5),
            ("GRC-EAST", "Test Islands", "GR", "Greece", 37, 24.5, 38.5, 26)));
    File.WriteAllText(Path.Combine(root, "countries-fixture.geojson"), """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","properties":{"ISO_A2":"-99","ISO_A2_EH":"NO","NAME":"Norway","NAME_LONG":"Norway","LABEL_X":9.68,"LABEL_Y":61.36},"geometry":{"type":"Polygon","coordinates":[[[4.99,58.0],[31.0,58.0],[31.0,71.0],[4.99,71.0],[4.99,58.0]]]}},
              {"type":"Feature","properties":{"ISO_A2":"GR","ISO_A2_EH":"GR","NAME":"Greece","NAME_LONG":"Greece","LABEL_X":21.7,"LABEL_Y":39.5},"geometry":{"type":"Polygon","coordinates":[[[20.0,35.0],[26.0,35.0],[26.0,41.0],[20.0,41.0],[20.0,35.0],[20.0,35.0]],[[21.0,36.0],[21.001,36.0],[21.0,36.0]]]}}
            ]}
            """);

    WriteLabelArchive(Path.Combine(root, "abroad-z14.pmtiles"));
    WritePmTiles(Path.Combine(root, "world-z8.pmtiles"), new Dictionary<(int, int, int), byte[]> { [(0, 0, 0)] = VectorTile(0, 0, 0) }, 0, 8, (-180, -85, 180, 85));
    File.WriteAllText(Path.Combine(root, "broken.pmtiles"), "PMTilez but not really an archive");
    File.WriteAllBytes(Path.Combine(root, "assets", "fonts", "Noto Sans Regular", "0-255.pbf"), [10, 20, 30]);
    // The pack holds the publisher's repository as one archive.
    System.IO.Compression.ZipFile.CreateFromDirectory(Path.Combine(root, "assets"), Path.Combine(root, "basemaps-assets.zip"), System.IO.Compression.CompressionLevel.Fastest, includeBaseDirectory: true);
    Directory.Delete(Path.Combine(root, "assets"), recursive: true);
    File.WriteAllText(Path.Combine(root, "secret.txt"), "not a map file");
    return root;
  }

  private static void WriteLabelArchive(string path)
  {
    var labels = new List<(string Layer, TileFeature Feature)>
    {
      ("pois", Point(1, Beach.Lat, East(Beach.Lat, Beach.Lon, 150).Lon, ("name", "Paralia Test"), ("kind", "beach"))),
      ("places", Point(2, North(Beach.Lat, Beach.Lon, 1_400).Lat, Beach.Lon, ("name", "Kato Chorio"), ("kind", "locality"), ("kind_detail", "village"))),
      ("pois", Point(3, North(Park.Lat, Park.Lon, 300).Lat, Park.Lon, ("name", "Test National Park"), ("kind", "national_park"))),
      ("pois", Point(4, Park.Lat, East(Park.Lat, Park.Lon, 50).Lon, ("name", "Monument X"), ("kind", "monument"))),
      ("places", Point(5, North(Hamlet.Lat, Hamlet.Lon, 500).Lat, Hamlet.Lon, ("name", "Αγία Μαρίνα"), ("kind", "locality"), ("kind_detail", "hamlet"))),
      ("places", Point(6, City.Lat, East(City.Lat, City.Lon, 2_000).Lon, ("name", "Megalopoli"), ("kind", "locality"), ("kind_detail", "city"))),
      ("places", Point(7, North(City.Lat, City.Lon, 500).Lat, City.Lon, ("name", "Νέα Πόλη"), ("name:en", "Nea Poli"), ("kind", "neighbourhood"), ("kind_detail", "suburb"))),
      ("places", Point(8, North(City.Lat, City.Lon, -300).Lat, City.Lon, ("name", "Single House"), ("kind", "locality"), ("kind_detail", "isolated_dwelling"))),
      ("pois", Point(9, Viewpoint.Lat, East(Viewpoint.Lat, Viewpoint.Lon, 50).Lon, ("name", "Big Park"), ("kind", "park"))),
      ("pois", Point(10, Viewpoint.Lat, East(Viewpoint.Lat, Viewpoint.Lon, 100).Lon, ("name", "Sunset Point"), ("kind", "viewpoint"))),
      ("pois", Point(11, North(Museum.Lat, Museum.Lon, 1_000).Lat, Museum.Lon, ("name", "Folk Museum"), ("kind", "museum"))),
      ("pois", Point(12, North(Museum.Lat, Museum.Lon, 800).Lat, Museum.Lon, ("name", "Bus stop"), ("kind", "bus_stop"))),
      ("earth", Point(13, North(Islet.Lat, Islet.Lon, 1_000).Lat, Islet.Lon, ("name", "Nisaki"), ("kind", "island"))),
      // Across the region border (24.5° E): a town the position in the western region must not take.
      ("places", Point(14, Border.Lat, East(Border.Lat, Border.Lon, 1_500).Lon, ("name", "Anatoli"), ("kind", "locality"), ("kind_detail", "town"))),
    };
    var tiles = new Dictionary<(int, int, int), List<(string Layer, TileFeature Feature)>>();
    foreach (var label in labels)
    {
      var (x, y) = PmTilesArchive.TileOf(label.Feature.Points[0].Lat, label.Feature.Points[0].Lon, MapLabels.LabelZoom);
      if (!tiles.TryGetValue((MapLabels.LabelZoom, x, y), out var list))
      {
        tiles[(MapLabels.LabelZoom, x, y)] = list = [];
      }

      list.Add(label);
    }

    var encoded = tiles.ToDictionary(
            tile => tile.Key,
            tile => VectorTile(tile.Key.Item1, tile.Key.Item2, tile.Key.Item3, tile.Value.GroupBy(l => l.Layer).Select(g => (g.Key, g.Select(l => l.Feature).ToArray())).ToArray()));
    WritePmTiles(path, encoded, 0, 14, (23, 37, 26, 38.5), leafDirectory: true, metadata: """{"attribution":"© Fixture contributors"}""");
  }

  // ---------- registers ----------

  private static void AddressRegisterAnswersNearInViewAndSearch(AddressRegister addresses)
  {
    Require(addresses.Count == 12, $"Every fixture address is read (got {addresses.Count}).");
    var near = addresses.Reverse(Town.Lat, Town.Lon);
    Require(near.Select(a => a.Text).SequenceEqual(["Storgata 5", "Storgata 15"]), $"Reverse lookup gives the addresses within 150 m, nearest first: {string.Join(", ", near.Select(a => a.Text))}.");
    Require(near[0].Metres == 0 && near[1].Metres == 80, "Each result has its distance in whole metres.");
    Require(near[0].PostTown == "Oslo" && near[0].Municipality == "Oslo" && near[0].MunicipalityNumber == "0301" && near[0].Postcode == "0155" && near[0].BuiltUpArea == "Oslo" && near[0].LocalArea == "SENTRUM", "Each result has its postcode, post town, municipality, built-up area and local area.");
    Require(addresses.Reverse(Town.Lat, Town.Lon, 250, 3).Select(a => a.Text).SequenceEqual(["Storgata 5", "Storgata 15", "Lilletorget 5"]), "The radius and limit apply.");
    Require(addresses.Reverse(Town.Lat, Town.Lon, 1_000, 100).Count == 5, "A wider radius reaches every town address.");

    var inView = addresses.InBox(Town.Lat - 0.001, Town.Lon - 0.001, Town.Lat + 0.002, Town.Lon + 0.005);
    Require(inView.Count == 4 && inView.All(a => a.HouseNumber is "5" or "15" or "55"), $"Every address in the box comes with its house number: {string.Join(", ", inView.Select(a => a.Text))}.");
    Require(addresses.InBox(Town.Lat - 1, Town.Lon - 1, Town.Lat + 1, Town.Lon + 1, 3).Count == 3, "The box limit applies.");
    Require(addresses.InBox(1, 1, 0, 0).Count == 0, "An inverted box has no addresses.");

    var hits = addresses.Search("storgata 5 oslo");
    Require(hits.Select(a => a.Text).SequenceEqual(["Storgata 5", "Storgata 55", "Storgata 15"]), $"Whole parts score before prefixes and parts found inside: {string.Join(", ", hits.Select(a => a.Text))}.");
    Require(addresses.Search("storgat").Select(a => a.Text).SequenceEqual(["Storgata 5", "Storgata 15", "Storgata 55", "Storgateveien 5"]), "Equal scores go to the shorter text first.");
    Require(addresses.Search("storgata nordby").Count == 0, "Every word must appear.");
    Require(addresses.Search("NORDBY, 12").Single().Text == "Nordbyveien 12", "Search ignores case and splits at commas.");
    Require(addresses.Search("0155", 2).Count == 2 && addresses.Search("   ").Count == 0, "Postcodes are searchable; an empty text has no results.");
  }

  private static void AddressIndexRoundTripsAndRebuildsWhenTheSourceChanges(string root, string indexRoot)
  {
    var source = AddressRegister.FindSource(Path.Combine(root, "addresses"))!;
    var index = Path.Combine(indexRoot, "addresses.bin");
    Require(File.Exists(index), "Loading the register writes its index.");
    var written = File.GetLastWriteTimeUtc(index);
    var again = AddressRegister.Load(source, index);
    Require(File.GetLastWriteTimeUtc(index) == written, "A matching index is read, not rebuilt.");
    Require(again.Search("storgata 5 oslo")[0].Text == "Storgata 5" && again.Reverse(Suburb.Lat, Suburb.Lon).Single().PostTown == "Nordby", "The index reads back the same register.");
    Require(again.MunicipalityRepresentative("0301") is { } row && again.MunicipalityName(row) == "Oslo", "Representative addresses survive the index.");

    var zip = Path.Combine(TempDirectory("zipped"), "addresses.zip");
    try
    {
      using (var archive = System.IO.Compression.ZipFile.Open(zip, System.IO.Compression.ZipArchiveMode.Create))
      using (var entry = archive.CreateEntry("Basisdata/matrikkelenAdresse.csv").Open())
      {
        entry.Write(File.ReadAllBytes(source));
      }

      Require(AddressRegister.FindSource(Path.GetDirectoryName(zip)!) == zip, "A zipped register is found.");
      Require(AddressRegister.Build(zip).Count == 12, "A zipped register is read.");
    }
    finally
    {
      Directory.Delete(Path.GetDirectoryName(zip)!, recursive: true);
    }

    File.AppendAllText(source, AddressCsv([new FixtureAddress(Town.Lat, Town.Lon, "Nygata 1", "0155", "Oslo", "Oslo", "0301")]).Split('\n', 2)[1]);
    var rebuilt = AddressRegister.Load(source, index);
    Require(rebuilt.Count == 13 && File.GetLastWriteTimeUtc(index) != written, "A changed source rebuilds the index.");
  }

  private static void PlaceNamesKeepMainNamesKindsAndMunicipalities(PlaceNameRegister names)
  {
    Require(names.Count == 7, $"Kept kinds are read and roads are not (got {names.Count}).");
    var chosen = names.Search("oaivebygda", 5);
    Require(chosen.Count == 1 && chosen[0].Name == "Oaivebygda" && chosen[0].PlaceNumber == 106, "The main name wins over a side name, and the first spelling holds.");
    Require(names.Search("sidebygda", 5).Count == 0, "Side names that lost are not searchable.");
    Require(names.Municipality("3010") is { Name: "Innlandkommune", CountyNumber: "39", CountyName: "Testfylke" }, "Municipalities come with their county from the register.");
    Require(names.Municipality("9999") is null, "A road reference's municipality is not a place's municipality.");
    Require(names.Search("vatnet", 5).Select(h => h.Name).SequenceEqual(["Storvatnet", "Punktvatnet"]), "Names are searchable by a part inside a word, the shorter name and municipality first.");
    Require(names.Search("storvatnet innlandkommune", 5).Single().Type == "vann", "Municipality words match too.");
  }

  private static void RegionsRoundTripThroughTheirIndex(string root, string indexRoot)
  {
    var source = AdminRegions.FindSource(root)!;
    var index = Path.Combine(indexRoot, "regions.bin");
    Require(File.Exists(index), "Loading the regions writes their index.");
    var indexed = AdminRegions.Load(source, index);
    var parsed = AdminRegions.Load(source);
    Require(indexed.Regions.Select(r => r.ToString()).SequenceEqual(parsed.Regions.Select(r => r.ToString())), "The index gives the same regions as the GeoJSON.");
    foreach (var (lat, lon) in new[] { Town, Beach, Border, (37.9, 24.51), (61.5, 10.0), (36.9, 23.5) })
    {
      Require(indexed.At(lat, lon)?.Code == parsed.At(lat, lon)?.Code, $"The index finds the same region at {lat}, {lon}.");
    }

    Require(indexed.At(Beach.Lat, Beach.Lon)?.Code == "GRC-TEST" && indexed.At(37.9, 24.51)?.Code == "GRC-EAST" && indexed.At(61.5, 10.0) is null, "Regions are found by containment.");
    Require(indexed.Nearby(61.05, 10.0)?.Code == "NOR-TEST" && indexed.Nearby(61.3, 10.0) is null, "Off a coast the nearest region within the rings is found, and none farther out.");
  }

  // ---------- naming ----------

  private static PlaceNaming NameAt(PlaceNamer namer, (double Lat, double Lon) position) =>
          namer.Name(position.Lat, position.Lon) ?? throw new InvalidOperationException($"No naming for {position}.");

  private static void NamesPositionsInNorway(PlaceNamer namer)
  {
    var town = NameAt(namer, Town);
    Require(town.Name == "Sentrum, Oslo" && town.PlaceHow == "local area" && town.Town == "Oslo", $"Without another post town or a settlement, the local statistical area names the place: {town.Name}.");
    Require(town.County == "Testregion" && town.Entities[1].Id == "admin1:NOR-TEST", "A municipality the place-name register does not know takes the region as its county.");
    Require(town.CountryCode == "NO" && town.Country == "Norway" && town.Address == "Storgata 5" && town.PlaceId == "no:municipality:0301/local-area:03010101", "The street address within 60 m and the place id are kept.");

    // A street address within 60 m and not at 70 m.
    var lonely = NameAt(namer, North(Lonely.Lat, Lonely.Lon, 40));
    Require(lonely.Address == "Enslig vei 1", "An address 40 m away is the street address.");
    Require(NameAt(namer, North(Lonely.Lat, Lonely.Lon, 70)).Address is null, "An address 70 m away is not.");

    // The post town, when it differs from the municipality.
    var suburb = NameAt(namer, North(Suburb.Lat, Suburb.Lon, 100));
    Require(suburb.Name == "Nordby, Fjellkommune" && suburb.PlaceHow == "post town", $"A post town other than the municipality is the local place: {suburb.Name}.");
    Require(suburb.County == "Testfylke" && suburb.Entities.Select(e => e.Id).SequenceEqual(["country:NO", "no:county:39", "no:municipality:3001", "no:municipality:3001/post-town:Nordby"]), $"The hierarchy has ids from the registers: {string.Join(", ", suburb.Entities.Select(e => e.Id))}.");
    Require(suburb.Entities.All(e => e.Lat is not null && e.Lon is not null) && suburb.Entities[1].ParentId == "country:NO" && suburb.Entities[3].ParentId == "no:municipality:3001", "Every place has a parent and a representative point.");

    // The municipality comes from the address, not from a named place across the water.
    var peninsula = NameAt(namer, North(Peninsula.Lat, Peninsula.Lon, 100));
    Require(peninsula.Town == "Vestkommune" && peninsula.Local == "Østbyen" && peninsula.PlaceHow == "tettbebyggelse", $"The municipality is the nearest address's: {peninsula.Name}.");

    // A farm 300 m away.
    var farm = NameAt(namer, Farmland);
    Require(farm.Name == "Nedre Gard, Fjellkommune" && farm.PlaceHow == "gard" && farm.PlaceId == "no:municipality:3001/name:102", $"A farm within its reach is the local place: {farm.Name}.");
    Require(NameAt(namer, East(Farmland.Lat, Farmland.Lon, -200)).Local is null, "A farm beyond its reach (500 m, reach 450 m) is not.");

    // The local statistical area.
    var hillside = NameAt(namer, Hillside);
    Require(hillside.Name == "Øvre Sandvika-Hagen, Fjellkommune" && hillside.PlaceHow == "local area" && hillside.PlaceId.EndsWith("/local-area:30010204", StringComparison.Ordinal), $"The local statistical area names the place: {hillside.Name}.");

    // Out in nature: 500 m from any address, 200 m from a peak.
    var peak = NameAt(namer, Mountain);
    Require(peak.Feature is { Name: "Høgtoppen", Kind: "peak" } && peak.Local == "Høgtoppen" && peak.Address is null, $"A peak 200 m away names a position out in nature: {peak.Name}.");
    Require(peak.Town == "Fjellkommune", "The municipality comes from the address within 2,500 m.");
    Require(NameAt(namer, North(Mountain.Lat, Mountain.Lon, -350)).Feature is null, "Within 200 m of an address there is no named feature.");

    // No address within 2,500 m: the lake the position is in; the municipality of the nearest named place.
    var lake = NameAt(namer, North(Lake.Lat, Lake.Lon, 300));
    Require(lake.Feature is { Name: "Storvatnet", Kind: "lake" } && lake.Name == "Storvatnet, Innlandkommune" && lake.County == "Testfylke", $"The smallest area around names the position: {lake.Name}.");
    Require(NameAt(namer, East(Hillside.Lat, Hillside.Lon, 1_500)).Feature is null, "A lake registered as a point is not an area.");

    // No address within 2,500 m: the municipality of the nearest named place keeps the address register's name for its number.
    var pasture = NameAt(namer, Pasture);
    Require(pasture.Name == "Fjellstølen, Fjellkommune" && pasture.Town == "Fjellkommune" && pasture.Entities[2] is { Id: "no:municipality:3001", Name: "Fjellkommune" }, $"One municipality has one name whichever register found it: {pasture.Name}.");

    // Off the coast outside every region: an address within 3 km says Norway.
    var sea = NameAt(namer, North(Harbour.Lat, Harbour.Lon, 1_500));
    Require(sea.CountryCode == "NO" && sea.Town == "Vestkommune" && sea.Address is null, $"A position at sea near an address is in Norway: {sea.Name}.");

    NorwegianOutdoorSpotPriorityAndWaterAreas();
  }

  private static void NorwegianOutdoorSpotPriorityAndWaterAreas()
  {
    // Verify added SpotReach types, EnglishKind entries, and AreaTypes fixes.
    foreach (var (kind, expectedReach, expectedEnglish) in new[]
    {
      ("skar", 300, "pass"),
      ("rygg", 350, "ridge"),
      ("varde", 200, "cairn"),
      ("utsiktspunkt", 250, "viewpoint"),
      ("alpinanlegg", 500, "ski area"),
      ("skiheis", 250, "ski lift"),
      ("badeplass", 250, "bathing place"),
      ("campingplass", 300, "campsite"),
      ("museumGalleriBibliotek", 150, "museum"),
    })
    {
      Require(PlaceNameRegister.SpotReach.TryGetValue(kind, out var reach) && reach == expectedReach, $"SpotReach[{kind}] must be {expectedReach}.");
      Require(PlaceNameRegister.EnglishKind.TryGetValue(kind, out var english) && english == expectedEnglish, $"EnglishKind[{kind}] must be {expectedEnglish}.");
    }

    Require(PlaceNameRegister.AreaTypes.Contains("isbre") && PlaceNameRegister.EnglishKind["isbre"] == "glacier", "isbre must be an AreaType mapped to glacier.");
    Require(PlaceNameRegister.AreaTypes.Contains("fonn") && PlaceNameRegister.EnglishKind["fonn"] == "glacier", "fonn must be an AreaType mapped to glacier.");
    Require(PlaceNameRegister.AreaTypes.Contains("innsjø") && PlaceNameRegister.EnglishKind["innsjø"] == "lake", "innsjø must be an AreaType mapped to lake.");
    Require(!PlaceNameRegister.AreaTypes.Contains("bre"), "Dead 'bre' typo must not remain in AreaTypes.");
    Require(PlaceNamer.RulesVersion >= 7, "PlaceNamer.RulesVersion must be bumped so existing libraries re-derive place names.");

    var root = TempDirectory("norway-outdoor-rules");
    try
    {
      (double Lat, double Lon) fjordLand = (60.45, 10.45);
      (double Lat, double Lon) straitLand = (60.52, 10.45);
      (double Lat, double Lon) ridgeSpot = (60.62, 10.45);
      (double Lat, double Lon) passSpot = (60.70, 10.45);
      (double Lat, double Lon) nearPostTown = (60.78, 10.45);
      (double Lat, double Lon) closePostTown = (60.82, 10.45);
      (double Lat, double Lon) glacierArea = (60.86, 10.45);
      var fjell = ("3001", "Fjellkommune");

      var addresses = AddressRegister.Build(new MemoryStream(Encoding.UTF8.GetBytes(AddressCsv([
        new FixtureAddress(North(fjordLand.Lat, fjordLand.Lon, -400).Lat, fjordLand.Lon, "Fjordveien 1", "3000", "Fjellkommune", fjell.Item2, fjell.Item1),
        new FixtureAddress(North(straitLand.Lat, straitLand.Lon, -400).Lat, straitLand.Lon, "Sundveien 1", "3000", "Fjellkommune", fjell.Item2, fjell.Item1),
        new FixtureAddress(North(ridgeSpot.Lat, ridgeSpot.Lon, -600).Lat, ridgeSpot.Lon, "Dalveien 1", "3000", "Fjellkommune", fjell.Item2, fjell.Item1),
        new FixtureAddress(North(passSpot.Lat, passSpot.Lon, -150).Lat, passSpot.Lon, "Skarveien 1", "3000", "Fjellkommune", fjell.Item2, fjell.Item1),
        new FixtureAddress(North(nearPostTown.Lat, nearPostTown.Lon, -250).Lat, nearPostTown.Lon, "Senterveien 1", "3001", "Nordby", fjell.Item2, fjell.Item1),
        new FixtureAddress(North(closePostTown.Lat, closePostTown.Lon, -250).Lat, closePostTown.Lon, "Senterveien 2", "3001", "Nordby", fjell.Item2, fjell.Item1),
      ]))));

      var gml = PlaceNamesGml([
        // Rectangular fjord and strait bounding boxes overlapping dry land.
        PlaceArea(201, "fjord", "Nordfjorden", fjordLand.Lat - 0.01, fjordLand.Lon - 0.02, fjordLand.Lat + 0.01, fjordLand.Lon + 0.02, fjell.Item1, fjell.Item2, "39", "Testfylke"),
        PlaceArea(202, "sundISjø", "Nordsundet", straitLand.Lat - 0.01, straitLand.Lon - 0.02, straitLand.Lat + 0.01, straitLand.Lon + 0.02, fjell.Item1, fjell.Item2, "39", "Testfylke"),
        // Broad rural bygdelagBygd 2.1 km away vs close outdoor ridge/peak spots.
        PlacePoint(203, "bygdelagBygd", "Østbygd", East(ridgeSpot.Lat, ridgeSpot.Lon, 2_100).Lat, East(ridgeSpot.Lat, ridgeSpot.Lon, 2_100).Lon, fjell.Item1, fjell.Item2, "39", "Testfylke"),
        PlacePoint(204, "rygg", "Solryggen", North(ridgeSpot.Lat, ridgeSpot.Lon, 260).Lat, ridgeSpot.Lon, fjell.Item1, fjell.Item2, "39", "Testfylke"),
        // A pass within 150 m of an address (address <= 200 m must suppress outdoor feature).
        PlacePoint(205, "skar", "Bratteskaret", passSpot.Lat, passSpot.Lon, fjell.Item1, fjell.Item2, "39", "Testfylke"),
        // A distant viewpoint (210 m / 250 m = 0.84 > 0.6) near a post town (250 m from address): post town stays local.
        PlacePoint(206, "utsiktspunkt", "Utsikten", North(nearPostTown.Lat, nearPostTown.Lon, 210).Lat, nearPostTown.Lon, fjell.Item1, fjell.Item2, "39", "Testfylke"),
        // A close viewpoint (100 m / 250 m = 0.40 <= SpotCloseShare 0.6) near the same non-rural post town (250 m from address): close-share promotes it.
        PlacePoint(208, "utsiktspunkt", "Utsikten Nord", North(closePostTown.Lat, closePostTown.Lon, 100).Lat, closePostTown.Lon, fjell.Item1, fjell.Item2, "39", "Testfylke"),
        // A glacier (isbre) area out in the mountains.
        PlaceArea(207, "isbre", "Storbreen", glacierArea.Lat - 0.01, glacierArea.Lon - 0.02, glacierArea.Lat + 0.01, glacierArea.Lon + 0.02, fjell.Item1, fjell.Item2, "39", "Testfylke"),
      ]);
      var names = PlaceNameRegister.Build(new MemoryStream(Encoding.UTF8.GetBytes(gml)));
      var regionsPath = Path.Combine(root, "regions.geojson");
      File.WriteAllText(regionsPath, RegionsGeoJson(("NOR-TEST", "Testregion", "NO", "Norway", 59, 9, 62, 12)));
      var countriesPath = Path.Combine(root, "countries.geojson");
      File.WriteAllText(countriesPath, """{"type":"FeatureCollection","features":[{"type":"Feature","properties":{"ISO_A2":"NO","ISO_A2_EH":"NO","NAME":"Norway","NAME_LONG":"Norway","LABEL_X":10.0,"LABEL_Y":60.5},"geometry":{"type":"Polygon","coordinates":[[[5,58],[31,58],[31,71],[5,71],[5,58]]]}}]}""");
      var loadedRegions = AdminRegions.Load(regionsPath);
      var outdoorNamer = new PlaceNamer(addresses, names, loadedRegions, CountryList.Load(countriesPath, loadedRegions), null);

      // Bbox-only fjord and strait stay secondary features, never promoted over dry-land town.
      var onFjord = NameAt(outdoorNamer, fjordLand);
      Require(onFjord.Local is null && onFjord.Name == "Fjellkommune" && onFjord.Feature is { Name: "Nordfjorden", Kind: "fjord" },
          $"A rectangular fjord bbox must stay secondary over a dry-land town: {onFjord}.");
      var onStrait = NameAt(outdoorNamer, straitLand);
      Require(onStrait.Local is null && onStrait.Name == "Fjellkommune" && onStrait.Feature is { Name: "Nordsundet", Kind: "strait" },
          $"A rectangular strait bbox must stay secondary over a dry-land town: {onStrait}.");

      // Outdoor ridge beats broad rural bygdelagBygd 2.1 km away when no address is within 200 m.
      var onRidge = NameAt(outdoorNamer, ridgeSpot);
      Require(onRidge.Local == "Solryggen" && onRidge.Name == "Solryggen, Fjellkommune" && onRidge.PlaceHow == "rygg" && onRidge.Feature is { Name: "Solryggen", Kind: "ridge" },
          $"An outdoor ridge spot must beat a broad bygdelagBygd 2.1 km away: {onRidge}.");

      // Negative: within 200 m of a street address, outdoor SpotReach does not apply.
      var nearAddress = NameAt(outdoorNamer, passSpot);
      Require(nearAddress.Feature is null && nearAddress.Local != "Bratteskaret",
          $"Within 200 m of a Matrikkelen address, outdoor spots must not override: {nearAddress}.");

      // Negative: a distant spot (> 0.6 share) does not override a distinct post town, while remaining as Feature.
      var atPostTown = NameAt(outdoorNamer, nearPostTown);
      Require(atPostTown.Local == "Nordby" && atPostTown.PlaceHow == "post town" && atPostTown.Feature is { Name: "Utsikten", Kind: "viewpoint" },
          $"A far outdoor spot (> SpotCloseShare) must not override a distinct post town: {atPostTown}.");

      // Positive: a close outdoor spot (<= SpotCloseShare 0.6) promotes ahead of a non-rural post town (250 m from address).
      var atCloseSpot = NameAt(outdoorNamer, closePostTown);
      Require(atCloseSpot.Local == "Utsikten Nord" && atCloseSpot.Name == "Utsikten Nord, Fjellkommune" && atCloseSpot.PlaceHow == "utsiktspunkt"
              && atCloseSpot.Feature is { Name: "Utsikten Nord", Kind: "viewpoint" },
          $"A close outdoor spot (<= SpotCloseShare) must promote ahead of a non-rural post town: {atCloseSpot}.");

      // Glacier (isbre) resolves cleanly as glacier.
      var onGlacier = NameAt(outdoorNamer, glacierArea);
      Require(onGlacier.Feature is { Name: "Storbreen", Kind: "glacier" } && onGlacier.Name == "Storbreen, Fjellkommune",
          $"An isbre area must resolve as glacier: {onGlacier}.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private static void NamesPositionsAbroad(PlaceNamer namer)
  {
    var beach = NameAt(namer, Beach);
    Require(beach.Local == "Paralia Test" && beach.Town == "Kato Chorio" && beach.Name == "Paralia Test, Kato Chorio", $"A beach 150 m away names the place before the village 1.4 km away: {beach.Name}.");
    Require(beach.Feature is { Name: "Paralia Test", Kind: "beach", SourceId: "map:pois:1" } && beach.PlaceHow == "beach", "The beach is the named feature.");
    Require(beach.CountryCode == "GR" && beach.Country == "Greece" && beach.County == "Test Attica", "Region and country come from the admin-1 region.");
    Require(beach.Entities.Select(e => e.Id).SequenceEqual(["country:GR", "admin1:GRC-TEST", "admin1:GRC-TEST/map:places:2", "admin1:GRC-TEST/map:places:2/map:pois:1"]), $"Abroad ids come from the region code and map feature ids: {string.Join(", ", beach.Entities.Select(e => e.Id))}.");

    var monument = NameAt(namer, Park);
    Require(monument.Local == "Monument X" && monument.Feature?.Kind == "monument", $"A monument 50 m away wins over the national park around it: {monument.Name}.");

    var hamlet = NameAt(namer, Hamlet);
    Require(hamlet.Name == "Agia Marina" && hamlet.PlaceHow == "hamlet", $"A Greek name without an English one is transliterated: {hamlet.Name}.");

    var city = NameAt(namer, City);
    Require(city.Name == "Nea Poli, Megalopoli" && city.PlaceHow == "suburb", $"A suburb within its reach in a city within 12 km: {city.Name}.");

    var viewpoint = NameAt(namer, Viewpoint);
    Require(viewpoint.Feature?.Name == "Sunset Point", $"Wide areas carry a penalty, so the viewpoint beats the park: {viewpoint.Feature?.Name}.");

    var museum = NameAt(namer, Museum);
    Require(museum.Local == "Folk Museum" && museum.PlaceHow == "nearest" && museum.Feature is null, $"Without a town or local place, the nearest label within 4 km names the place: {museum.Name}.");

    var islet = NameAt(namer, Islet);
    Require(islet.Town == "Nisaki" && islet.Name == "Nisaki", $"The island names the place when no town does: {islet.Name}.");

    var border = NameAt(namer, Border);
    Require(border.Town is null && border.County == "Test Attica" && border.Name == "Test Attica", $"A town across the region border does not name the place: {border.Name}.");

    var plain = NameAt(namer, (37.1, 23.9));
    Require(plain.Name == "Test Attica" && plain.PlaceId == "admin1:GRC-TEST", "Without labels a position is named by its region.");
  }

  private static void NamesUnnamedAreasAndRejectsNonPositions(PlaceNamer namer)
  {
    var sea = NameAt(namer, (66.04, 2.0));
    Require(sea.Unnamed && sea.Name == "Photo area near 66.0, 2.0" && sea.Country == PlaceNamer.UnnamedCountry && sea.CountryCode is null && sea.PlaceId == "area:66.0,2.0", $"A position with no name is an unnamed 0.1° area: {sea.Name}.");
    Require(PlaceNamer.UnnamedArea(-0.04, -12.35).Name == "Photo area near 0.0, -12.3" || PlaceNamer.UnnamedArea(-0.04, -12.35).Name == "Photo area near 0.0, -12.4", "Unnamed areas never read -0.0.");
    Require(PlaceNamer.UnnamedArea(-33.87, 151.21).PlaceId == "area:-33.9,151.2", "Southern and eastern areas keep their signs.");
    Require(namer.Name(0, 0) is null && namer.Name(91, 0) is null && namer.Name(double.NaN, 1) is null, "Exactly 0, 0, out-of-range and non-finite values are not positions.");
    Require(PlaceNamer.NameOf("A", "A", "C") == "A" && PlaceNamer.NameOf(null, null, "C") == "C" && PlaceNamer.NameOf(null, null, null) is null, "The name rule drops a local place equal to its town and falls back to the county.");
  }

  private static void CoalescesByRoundedPosition(PlaceNamer namer)
  {
    var cache = new PlaceNamingCache(namer);
    var first = cache.Name(Lonely.Lat + 0.00001, Lonely.Lon + 0.00002);
    var second = cache.Name(Lonely.Lat - 0.00002, Lonely.Lon - 0.00001);
    Require(ReferenceEquals(first, second) && cache.Count == 1, "Positions that round to the same 0.0001° share one answer.");
    Require(!ReferenceEquals(first, cache.Name(Lonely.Lat + 0.0002, Lonely.Lon)) && cache.Count == 2, "A position in another rounding cell gets its own answer.");
    Require(first?.Address == "Enslig vei 1", "The shared answer is the rounded position's.");
    var exact = new PlaceNamingCache(namer, decimals: 7);
    Require(!ReferenceEquals(exact.Name(Lonely.Lat, Lonely.Lon), exact.Name(Lonely.Lat + 0.00001, Lonely.Lon)), "At 7 decimals only equal positions share an answer.");
  }

  // ---------- routes and basemap ----------

  private static void TrailsInView(TrailRegister trails)
  {
    Require(trails.RouteCount == 4, "Every route kind is read.");
    var near = trails.RoutesInView(59.99, 9.99, 60.01, 10.01);
    Require(near.Count == 1 && trails.RouteKind(near[0]) == "foot" && trails.RouteName(near[0]) == "Toppturen · Rundt vannet", "A route in view comes with its kind and up to three distinct names, without 'Ukjent'.");
    using var json = JsonDocument.Parse(trails.InViewGeoJson(59.99, 9.99, 60.01, 10.01));
    var feature = json.RootElement.GetProperty("features")[0];
    var coordinates = feature.GetProperty("geometry").GetProperty("coordinates");
    Require(coordinates.GetArrayLength() == 3, "Points closer than 6 m to the one kept before them are dropped.");
    Require(coordinates[0][0].GetDouble() == 10.0 && coordinates[0][1].GetDouble() == 60.0, "Coordinates are longitude, latitude.");
    Require(feature.GetProperty("properties").GetProperty("marked").GetBoolean() && feature.GetProperty("properties").GetProperty("grade").GetString() == "B", "Marking and grade are kept.");
    Require(trails.RoutesInView(59.0, 9.0, 61.0, 11.9).Count == 3, "A view of 5.8 square degrees has routes.");
    Require(trails.RoutesInView(59.0, 9.0, 61.0, 12.1).Count == 0, "A view over 6 square degrees has none.");
    Require(trails.RoutesInView(double.NaN, 9, 60, 10).Count == 0 && trails.RoutesInView(60, 10, 59, 9).Count == 0, "Views that are not finite or inverted have none.");
    using var wide = JsonDocument.Parse(trails.InViewGeoJson(59.0, 9.0, 61.0, 11.9));
    Require(wide.RootElement.GetProperty("features").EnumerateArray().All(f => f.GetProperty("geometry").GetProperty("coordinates").GetArrayLength() == 2), "A wide view keeps about one point per 1/400 of its width, and always the last.");
  }

  private static void BuildsBasemapFromCountryOutlinesAndShapefiles(string root)
  {
    using var fromCountries = JsonDocument.Parse(Basemap.Build(root)!);
    var land = fromCountries.RootElement.GetProperty("land");
    Require(land.GetArrayLength() == 2 && fromCountries.RootElement.GetProperty("lakes").GetArrayLength() == 0, "Without land and lakes files the country outlines are the land; rings under 4 points are dropped.");
    var ring = land[0].EnumerateArray().Select(v => v.GetDouble()).ToArray();
    Require(ring[..4].SequenceEqual([4.99, 58.0, 31.0, 71.0]) && ring.Length == 4 + 10, "Each ring starts with its bounding box, rounded to 0.01°.");

    var shapes = TempDirectory("basemap");
    try
    {
      File.WriteAllBytes(Path.Combine(shapes, "ne_110m_land.shp"), Shapefile([[(0.004, 0.0), (10.0, 0.0), (10.0, 10.0), (0.0, 10.0), (0.004, 0.0)]]));
      File.WriteAllBytes(Path.Combine(shapes, "ne_110m_lakes.shp"), Shapefile([[(1.0, 1.0), (2.0, 1.0), (2.0, 2.0), (1.0, 1.0)], [(3, 3), (4, 3), (3, 3)]]));
      using var fromShapes = JsonDocument.Parse(Basemap.Build(shapes)!);
      var shapeLand = fromShapes.RootElement.GetProperty("land")[0].EnumerateArray().Select(v => v.GetDouble()).ToArray();
      Require(shapeLand.SequenceEqual([0, 0, 10, 10, 0, 0, 10, 0, 10, 10, 0, 10, 0, 0]), $"Shapefile land rings are read and rounded: {string.Join(",", shapeLand)}.");
      Require(fromShapes.RootElement.GetProperty("lakes").GetArrayLength() == 1, "Lakes come from the lakes file.");
    }
    finally
    {
      Directory.Delete(shapes, recursive: true);
    }
  }

  // An ESRI shapefile of one polygon record per ring.
  private static byte[] Shapefile(IReadOnlyList<(double X, double Y)[]> rings)
  {
    var body = new MemoryStream();
    var writer = new BinaryWriter(body);
    var number = 1;
    foreach (var ring in rings)
    {
      var content = 44 + 4 + (ring.Length * 16);
      writer.Write(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(number++));
      writer.Write(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(content / 2));
      writer.Write(5);
      writer.Write(new byte[32]);
      writer.Write(1);
      writer.Write(ring.Length);
      writer.Write(0);
      foreach (var (x, y) in ring)
      {
        writer.Write(x);
        writer.Write(y);
      }
    }

    var header = new byte[100];
    return [.. header, .. body.ToArray()];
  }

  // ---------- archives and routes ----------

  /// <summary>While Node cannot say where the packs are, a run knows no geodata and requests do not wait for it.</summary>
  private static async Task ARunWithoutAnAnswerKnowsNoGeodataAsync(string indexRoot)
  {
    using var geodata = new GeodataService(new GeodataOptions(() => null, indexRoot) { WaitForFolders = TimeSpan.Zero });
    Require(geodata.Archives().Count == 0 && geodata.ResolveMapFile("assets/fonts/x.pbf") is null, "Nothing is served without an answer.");
    var namer = await geodata.Namer;
    Require(namer is not null && !geodata.KnowsItsData, "A run without an answer goes on, and says it knows no geodata, so no place is named again for it.");
  }

  private static void ListsArchivesAndResolvesOnlyMapFiles(GeodataService geodata)
  {
    var archives = geodata.Archives();
    Require(archives.Select(a => a.Name).SequenceEqual(["abroad-z14.pmtiles", "world-z8.pmtiles"]), $"Only files with the PMTiles header are listed: {string.Join(", ", archives.Select(a => a.Name))}.");
    Require(archives[0] is { MaxZoom: 14, TileType: "mvt", Attribution: "© Fixture contributors" } && archives[0].Bounds.SequenceEqual([23.0, 37.0, 26.0, 38.5]), "An archive lists its zooms, type, bounds and attribution.");
    Require(geodata.ResolveMapFile("abroad-z14.pmtiles") is not null && geodata.ResolveMapFile("assets/fonts/Noto Sans Regular/0-255.pbf") is not null, "Archives and style assets resolve.");
    foreach (var name in new[] { "secret.txt", "broken.pmtiles", "../secret.txt", "assets/../secret.txt", "names/stedsnavn.gml", "C:/Windows/win.ini", "assets\\fonts\\x.pbf", "" })
    {
      Require(geodata.ResolveMapFile(name) is null, $"'{name}' is not a map file.");
    }
  }

  private static async Task ServesGeodataRoutesAsync(GeodataService geodata)
  {
    var builder = WebApplication.CreateSlimBuilder();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Logging.ClearProviders();
    await using var app = builder.Build();
    app.MapGeodataEndpoints(geodata);
    await app.StartAsync();
    var url = app.Urls.First();
    using var client = new HttpClient { BaseAddress = new Uri(url) };
    async Task<JsonElement> Json(string path)
    {
      var response = await client.GetAsync(path);
      Require(response.StatusCode == HttpStatusCode.OK, $"{path} answers 200 (got {(int)response.StatusCode}).");
      using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
      return document.RootElement.Clone();
    }

    string Q(double value) => value.ToString(CultureInfo.InvariantCulture);

    var reverse = await Json($"/api/app/geodata/reverse?lat={Q(Town.Lat)}&lon={Q(Town.Lon)}");
    Require(reverse.GetProperty("source").GetString() == AddressRegister.SourceName && reverse.GetProperty("results").GetArrayLength() == 2, "Reverse answers with its source and the addresses within 150 m.");
    Require(reverse.GetProperty("results")[1].GetProperty("metres").GetInt32() == 80 && reverse.GetProperty("results")[0].GetProperty("postTown").GetString() == "Oslo", "Reverse results carry distance and post town.");
    Require((await Json($"/api/app/geodata/reverse?lat={Q(Town.Lat)}&lon={Q(Town.Lon)}&radius=60&limit=1")).GetProperty("results").GetArrayLength() == 1, "Radius and limit apply.");
    var bad = await client.GetAsync("/api/app/geodata/reverse?lat=0&lon=0");
    Require(bad.StatusCode == HttpStatusCode.BadRequest && (await bad.Content.ReadAsStringAsync()).Contains("invalid_position", StringComparison.Ordinal), "0, 0 is not a position.");

    var inView = await Json($"/api/app/geodata/addresses?s={Q(Town.Lat - 0.001)}&w={Q(Town.Lon - 0.001)}&n={Q(Town.Lat + 0.002)}&e={Q(Town.Lon + 0.005)}");
    var first = inView.GetProperty("addresses")[0];
    Require(inView.GetProperty("addresses").GetArrayLength() == 4 && first.GetArrayLength() == 4 && first[2].ValueKind == JsonValueKind.String, "Addresses in view are [lat, lon, house number, text].");
    Require((await client.GetAsync("/api/app/geodata/addresses?s=2&w=0&n=1&e=1")).StatusCode == HttpStatusCode.BadRequest, "An inverted box is refused.");

    var search = await Json("/api/app/geodata/search?q=storgata%205%20oslo");
    Require(search.GetProperty("results")[0].GetProperty("text").GetString() == "Storgata 5" && search.GetProperty("results").GetArrayLength() == 3, "Search answers with addresses by score.");
    var placeSearch = await Json("/api/app/geodata/search?q=storvatnet");
    Require(placeSearch.GetProperty("places")[0].GetProperty("kind").GetString() == "lake" && placeSearch.GetProperty("places")[0].GetProperty("municipality").GetString() == "Innlandkommune", "Search answers with place names too.");

    var name = await Json($"/api/app/geodata/name?lat={Q(Farmland.Lat)}&lon={Q(Farmland.Lon)}");
    Require(name.GetProperty("place").GetProperty("name").GetString() == "Nedre Gard, Fjellkommune", "A position is named through the route.");

    var trails = await Json("/api/app/geodata/trails?s=59.99&w=9.99&n=60.01&e=10.01");
    Require(trails.GetProperty("type").GetString() == "FeatureCollection" && trails.GetProperty("features").GetArrayLength() == 1, "Routes in view are GeoJSON.");
    Require((await Json("/api/app/geodata/trails?s=59&w=0&n=61&e=12")).GetProperty("features").GetArrayLength() == 0, "A view over 6 square degrees gets no routes.");
    Require((await Json("/api/app/geodata/trails")).GetProperty("features").GetArrayLength() == 0, "A request without a view gets no routes.");

    Require((await Json("/api/app/geodata/basemap")).GetProperty("land").GetArrayLength() == 2, "The basemap outlines are served.");
    var status = await Json("/api/app/geodata/status");
    Require(status.GetProperty("datasets").EnumerateArray().Any(d => d.GetProperty("dataset").GetString() == "addresses" && d.GetProperty("state").GetString() == "loaded"), "Status lists how each dataset loaded.");
    Require((await Json("/api/app/maps/archives")).GetProperty("archives").GetArrayLength() == 2, "Map archives are listed.");

    var archivePath = geodata.ResolveMapFile("abroad-z14.pmtiles")!;
    var bytes = await File.ReadAllBytesAsync(archivePath);
    using var ranged = new HttpRequestMessage(HttpMethod.Get, "/api/app/maps/files/abroad-z14.pmtiles");
    ranged.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 126);
    var header = await client.SendAsync(ranged);
    var headerBytes = await header.Content.ReadAsByteArrayAsync();
    Require(header.StatusCode == HttpStatusCode.PartialContent && headerBytes.SequenceEqual(bytes[..127]), "A byte range of an archive is served as partial content.");
    Require(header.Content.Headers.ContentRange?.Length == bytes.Length, "The range answer names the archive's length.");
    using var tail = new HttpRequestMessage(HttpMethod.Get, "/api/app/maps/files/abroad-z14.pmtiles");
    tail.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(null, 10);
    Require((await (await client.SendAsync(tail)).Content.ReadAsByteArrayAsync()).SequenceEqual(bytes[^10..]), "A suffix range reads the archive's end.");
    Require((await client.GetByteArrayAsync("/api/app/maps/files/assets/fonts/Noto%20Sans%20Regular/0-255.pbf")).SequenceEqual(new byte[] { 10, 20, 30 }), "Style assets are served.");
    var post = await client.PostAsync("/api/app/geodata/reverse?lat=1&lon=1", null);
    Require(post.StatusCode == HttpStatusCode.MethodNotAllowed && post.Content.Headers.Allow.Order().SequenceEqual(["GET", "HEAD"]), "Geodata routes only read.");
    foreach (var path in new[] { "/api/app/maps/files/secret.txt", "/api/app/maps/files/..%2Fsecret.txt", "/api/app/maps/files/names/stedsnavn.gml" })
    {
      var response = await client.GetAsync(path);
      Require(response.StatusCode == HttpStatusCode.NotFound, $"{path} is not served (got {(int)response.StatusCode}).");
    }

    await app.StopAsync();
  }
}
