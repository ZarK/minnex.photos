using System.Collections.Concurrent;
using System.Globalization;

namespace Minnex.Photos.Sidecar;

/// <summary>Place hierarchy levels of a <see cref="PlaceEntity"/>.</summary>
public static class PlaceLevels
{
  public const string Country = "country";
  public const string County = "county";
  public const string Town = "town";
  public const string Local = "local";
  public const string UnnamedArea = "unnamed_area";
}

/// <summary>
/// A place of the hierarchy (country › county or region › municipality or town › local place) with
/// an id taken from its source dataset, so naming again keeps it: an ISO country code, a county or
/// municipality number, a place-name register number, a local statistical area number, an admin-1
/// code, a map feature id. A local place is the local name within its municipality or town, so its
/// id carries the parent's id. <see cref="Lat"/> and <see cref="Lon"/> are a point that stands for
/// the place.
/// </summary>
public sealed record PlaceEntity(
        string Id,
        string Level,
        string Name,
        string? ParentId,
        string? CountryCode,
        double? Lat,
        double? Lon);

/// <summary>A named feature a position is at: a peak, a waterfall, a lake, a bay, a beach, a campsite.</summary>
public sealed record PlaceFeature(string Name, string Kind, string? SourceId);

/// <summary>
/// Where a position is, as people say it. <see cref="PlaceId"/> is the finest place entity;
/// <see cref="Name"/> follows the name rule ("Local, Municipality", else one part alone);
/// <see cref="Address"/> is the register's street address within 60 m; <see cref="PlaceHow"/> says
/// which rule named the local place (for diagnostics). A position without any name is an unnamed
/// area: a 0.1° cell under the country "Unnamed areas".
/// </summary>
public sealed record PlaceNaming(
        string PlaceId,
        string Name,
        string? Local,
        string? Town,
        string? County,
        string Country,
        string? CountryCode,
        string? Address,
        PlaceFeature? Feature,
        string? PlaceHow,
        bool Unnamed,
        IReadOnlyList<PlaceEntity> Entities);

/// <summary>
/// Names a position offline from the geodata: in Norway from the address register and the
/// place-name register; abroad from the admin-1 regions and the offline map's labels. Every part
/// is optional: without the registers a position in Norway is named as abroad, and without map
/// archives a position abroad is named by its region. Safe for concurrent use.
/// </summary>
public sealed class PlaceNamer
{
  public const string UnnamedCountry = "Unnamed areas";
  public const string NorwayCode = "NO";

  /// <summary>Named spots abroad by the map's point-of-interest kinds, with how far each names its surroundings (metres).</summary>
  public static readonly IReadOnlyDictionary<string, int> SpotReachAbroad = new Dictionary<string, int>(StringComparer.Ordinal)
  {
    ["beach"] = 400, ["bay"] = 1_500, ["peak"] = 700, ["volcano"] = 1_500, ["nature_reserve"] = 2_500, ["national_park"] = 4_000,
    ["protected_area"] = 2_500, ["archaeological_site"] = 700, ["camp_site"] = 400, ["caravan_site"] = 400, ["bathing_place"] = 300,
    ["viewpoint"] = 250, ["attraction"] = 300, ["marina"] = 400, ["cape"] = 800, ["peninsula"] = 4_000, ["ruins"] = 400, ["castle"] = 400,
    ["fort"] = 400, ["monument"] = 200, ["memorial"] = 150, ["waterfall"] = 400, ["lighthouse"] = 400, ["glacier"] = 3_000, ["cliff"] = 500,
    ["cave_entrance"] = 200, ["zoo"] = 500, ["theme_park"] = 700, ["water_park"] = 400, ["ski"] = 1_500, ["winter_sports"] = 1_500,
    ["water"] = 800, ["park"] = 500, ["garden"] = 300, ["museum"] = 150, ["stadium"] = 300, ["golf_course"] = 700, ["harbour"] = 500,
    ["spring"] = 200, ["hot_spring"] = 300, ["reef"] = 800, ["island"] = 3_000, ["islet"] = 700, ["archipelago"] = 6_000,
  };

  /// <summary>Wide areas name a position only when no landmark, beach or peak does: their score carries this penalty.</summary>
  public const double WideAreaPenalty = 0.35;

  /// <summary>A named spot names the local place ahead of the settlement when the position is within this share of its reach.</summary>
  public const double SpotCloseShare = 0.6;

  private static readonly IReadOnlySet<string> WideAreas = new HashSet<string>(StringComparer.Ordinal)
  {
    "protected_area", "national_park", "nature_reserve", "park", "water", "garden", "golf_course", "peninsula", "archipelago",
  };

  private static readonly IReadOnlyDictionary<string, string> FeatureKindAbroad = new Dictionary<string, string>(StringComparer.Ordinal)
  {
    ["nature_reserve"] = "nature reserve", ["national_park"] = "national park", ["protected_area"] = "protected area",
    ["archaeological_site"] = "archaeological site", ["camp_site"] = "campsite", ["caravan_site"] = "campsite", ["bathing_place"] = "bathing place",
    ["cave_entrance"] = "cave", ["theme_park"] = "theme park", ["water_park"] = "water park", ["winter_sports"] = "ski area",
    ["golf_course"] = "golf course", ["hot_spring"] = "hot spring", ["water"] = "water",
  };

  /// <summary>Broad rural settlement kinds in Norway that a specific outdoor spot beats when no address is within 200 m.</summary>
  private static readonly IReadOnlySet<string> BroadRuralSettlements = new HashSet<string>(StringComparer.Ordinal)
  {
    "bygdelagBygd", "grend", "gard", "navnegard", "bruk",
  };

  /// <summary>The version of the naming rules; places named by other rules are named again (<see cref="PlaceDerivation.GeodataVersion"/>).</summary>
  public const int RulesVersion = 7;

  /// <summary>Whether a naming's local place came from a specific named spot (an airport, a Norwegian SpotReach feature, or an abroad non-wide POI).</summary>
  internal static bool HasSpecificSpotLocal(PlaceNaming? naming) =>
      naming is { Local: not null, Feature: not null, PlaceHow: { } how }
      && (how == "airport"
          || PlaceNameRegister.SpotReach.ContainsKey(how)
          || (SpotReachAbroad.ContainsKey(how) && !WideAreas.Contains(how)));

  /// <summary>How far from a city its sprawl names a place, how much sooner the map writes the city's name, and how many times as many live there.</summary>
  private const double SprawlReachMetres = 12_000;
  private const int SprawlZoomLead = 3;
  private const double SprawlPopulationFactor = 2;

  private static readonly IReadOnlyDictionary<string, int> SettlementReachAbroad = new Dictionary<string, int>(StringComparer.Ordinal)
  {
    ["city"] = 12_000, ["town"] = 6_000, ["village"] = 3_000, ["hamlet"] = 1_200, ["suburb"] = 1_500, ["quarter"] = 1_200, ["neighbourhood"] = 800,
  };

  private readonly AddressRegister? addresses;
  private readonly PlaceNameRegister? names;
  private readonly AdminRegions? regions;
  private readonly CountryList countries;
  private readonly MapLabels? labels;

  // The address register's name of each municipality, and the points that stand for
  // municipalities and counties, by number, worked out once.
  private readonly Dictionary<string, string> municipalityNames = new(StringComparer.Ordinal);
  private readonly Dictionary<string, (double Lat, double Lon)> municipalityPoints = new(StringComparer.Ordinal);
  private readonly Dictionary<string, (double Lat, double Lon)> countyPoints = new(StringComparer.Ordinal);

  public PlaceNamer(AddressRegister? addresses, PlaceNameRegister? names, AdminRegions? regions, CountryList countries, MapLabels? labels)
  {
    this.addresses = addresses;
    this.names = names;
    this.regions = regions;
    this.countries = countries;
    this.labels = labels;
    if (addresses is null)
    {
      return;
    }

    // A municipality stands at its representative address; a county at the point of its
    // municipality with the most addresses.
    foreach (var (number, name) in addresses.Municipalities())
    {
      if (name.Length > 0)
      {
        municipalityNames[number] = name;
      }

      if (addresses.MunicipalityRepresentative(number) is { } row)
      {
        municipalityPoints[number] = (addresses.Lat(row), addresses.Lon(row));
      }
    }

    foreach (var county in names?.Municipalities.Where(m => m.CountyNumber is not null).GroupBy(m => m.CountyNumber!) ?? [])
    {
      var largest = county.MaxBy(m => addresses.MunicipalityAddressCount(m.Number))!;
      if (municipalityPoints.TryGetValue(largest.Number, out var point))
      {
        countyPoints[county.Key] = point;
      }
    }
  }

  /// <summary>Names the position; null when it is not a position (out of range, not finite, or exactly 0, 0).</summary>
  public PlaceNaming? Name(double lat, double lon)
  {
    if (!GeoMath.IsPosition(lat, lon))
    {
      return null;
    }

    var region = regions?.At(lat, lon);

    // Out at sea off the coast, no region holds the position: an address within 3 km says it is still Norway.
    var inNorway = region is not null
            ? region.CountryCode == NorwayCode && (addresses is not null || names is not null)
            : addresses?.Nearest(lat, lon, 3_000) is not null;
    return inNorway ? NameInNorway(lat, lon, region) : NameAbroad(lat, lon, region);
  }

  /// <summary>The unnamed area of a position: the 0.1° cell named from the position rounded to one decimal.</summary>
  public static PlaceNaming UnnamedArea(double lat, double lon)
  {
    var key = $"{Decimal1(lat)}, {Decimal1(lon)}";
    var id = $"area:{Decimal1(lat)},{Decimal1(lon)}";
    var entity = new PlaceEntity(id, PlaceLevels.UnnamedArea, $"Photo area near {key}", null, null, Math.Round(lat, 1), Math.Round(lon, 1));
    return new PlaceNaming(id, entity.Name, null, null, null, UnnamedCountry, null, null, null, null, true, [entity]);
  }

  private PlaceNaming NameInNorway(double lat, double lon, AdminRegion? region)
  {
    var address = addresses?.Nearest(lat, lon, 2_500);
    var near = address is { Metres: <= 300 } ? address : null;
    string? municipalityNumber = null;
    string? municipalityName = null;
    RegisterMunicipality? registerMunicipality = null;
    if (address is { } found)
    {
      municipalityNumber = addresses!.MunicipalityNumber(found.Row);
      municipalityName = NullIfEmpty(addresses.MunicipalityName(found.Row));
      registerMunicipality = names?.Municipality(municipalityNumber);
    }
    else if (names?.NearestWithMunicipality(lat, lon) is { } place)
    {
      // The address register's name for the number, so one municipality has one name.
      registerMunicipality = names.Municipality(place.MunicipalityNumber);
      municipalityNumber = registerMunicipality?.Number;
      municipalityName = municipalityNumber is not null && municipalityNames.TryGetValue(municipalityNumber, out var addressName)
              ? addressName
              : registerMunicipality?.Name;
    }

    // The county: from the place-name register's municipality table, else the region.
    var countyName = registerMunicipality?.CountyName;
    var countyId = registerMunicipality?.CountyNumber is { } countyNumber ? $"no:county:{countyNumber}" : null;
    if (countyName is null && region is not null)
    {
      countyName = region.Name;
      countyId = $"admin1:{region.Code}";
    }

    // The local place: the post town where it is more local than the municipality (a suburb, a
    // village), else the farm, hamlet or built-up area it is at, else the local statistical area.
    string? local = null;
    string? how = null;
    string? localKey = null;
    (double Lat, double Lon)? localPoint = null;
    if (near is { } n && NullIfEmpty(addresses!.PostTown(n.Row)) is { } postTown
            && !string.Equals(postTown, municipalityName, StringComparison.OrdinalIgnoreCase)
            && !IsPostalDistrictOf(postTown, municipalityName))
    {
      local = postTown;
      how = "post town";
      localKey = $"post-town:{postTown}";
      var representative = addresses.PostTownRepresentative(n.Row);
      localPoint = (addresses.Lat(representative), addresses.Lon(representative));
    }

    if (local is null && names?.Settlement(lat, lon) is { } settlement)
    {
      local = settlement.Name;
      how = settlement.Type;
      localKey = $"name:{settlement.PlaceNumber}";
      localPoint = (settlement.Lat, settlement.Lon);
    }

    if (local is null && near is { } close && addresses!.LocalArea(close.Row) is { } localArea)
    {
      local = PlaceText.WordCase(localArea);
      how = "local area";
      localKey = $"local-area:{addresses.LocalAreaNumber(close.Row) ?? localArea}";
      var representative = addresses.LocalAreaRepresentative(close.Row);
      localPoint = representative < 0 ? null : (addresses.Lat(representative), addresses.Lon(representative));
    }

    // At an airport: the airport is where people say they were, not its municipality or the farm next to it.
    var airport = Airport(lat, lon);
    if (airport is { } at)
    {
      local = at.Name;
      how = "airport";
      localKey = at.Key;
      localPoint = (at.Lat, at.Lon);
    }

    // Out in nature (no address within 200 m): the named feature. Close outdoor spots promote into local ahead of
    // surrounding settlements (mirroring NameAbroad's SpotCloseShare), and outdoor spots beat broad rural settlements;
    // rectangular bbox-only fjords and straits stay secondary features over dry-land town or county names.
    var feature = airport is null && address is not { Metres: <= 200 } ? names?.Feature(lat, lon) : null;
    if (feature is not null)
    {
      var isSpot = PlaceNameRegister.SpotReach.ContainsKey(feature.Type);
      var promoteSpot = isSpot && (feature.Score <= SpotCloseShare || (how is not null && BroadRuralSettlements.Contains(how)));
      var secondaryOnly = PlaceNameRegister.SecondaryOnlyAreaTypes.Contains(feature.Type) && (municipalityName is not null || countyName is not null);
      if (promoteSpot || (local is null && !secondaryOnly))
      {
        local = feature.Name;
        how = feature.Type;
        localKey = $"name:{feature.PlaceNumber}";
        localPoint = (feature.Lat, feature.Lon);
      }
    }

    var countryName = countries.Name(NorwayCode) ?? "Norway";
    var entities = new List<PlaceEntity>();
    var countryId = $"country:{NorwayCode}";
    var countryPoint = countries.Point(NorwayCode);
    entities.Add(new PlaceEntity(countryId, PlaceLevels.Country, countryName, null, NorwayCode, countryPoint?.Lat, countryPoint?.Lon));
    var parent = countryId;
    if (countyName is not null && countyId is not null)
    {
      var point = countyId.StartsWith("admin1:", StringComparison.Ordinal) ? (region!.Lat, region.Lon) : CountyPoint(registerMunicipality?.CountyNumber);
      entities.Add(new PlaceEntity(countyId, PlaceLevels.County, countyName, parent, NorwayCode, point?.Lat, point?.Lon));
      parent = countyId;
    }

    if (municipalityName is not null && municipalityNumber is not null)
    {
      var id = $"no:municipality:{municipalityNumber}";
      var point = MunicipalityPoint(municipalityNumber);
      entities.Add(new PlaceEntity(id, PlaceLevels.Town, municipalityName, parent, NorwayCode, point?.Lat, point?.Lon));
      parent = id;
    }

    if (local is not null && localKey is not null)
    {
      entities.Add(new PlaceEntity($"{parent}/{localKey}", PlaceLevels.Local, local, parent, NorwayCode, localPoint?.Lat, localPoint?.Lon));
    }

    var name = airport is { } named ? named.Name : NameOf(local, municipalityName, countyName);
    if (name is null)
    {
      return UnnamedArea(lat, lon);
    }

    return new PlaceNaming(
            entities[^1].Id,
            name,
            local,
            municipalityName,
            countyName,
            countryName,
            NorwayCode,
            address is { Metres: <= 60 } street ? addresses!.Text(street.Row) : null,
            airport is { } airportFeature ? new PlaceFeature(airportFeature.Name, "airport", airportFeature.Key)
                : feature is null ? null : new PlaceFeature(feature.Name, PlaceNameRegister.EnglishKind.GetValueOrDefault(feature.Type, feature.Type), $"no:name:{feature.PlaceNumber}"),
            how,
            false,
            entities);
  }

  private PlaceNaming NameAbroad(double lat, double lon, AdminRegion? region)
  {
    var all = labels?.Around(lat, lon) ?? [];
    var coastRegion = region ?? regions?.Nearby(lat, lon);
    bool InRegion(MapLabel label) => coastRegion is null || regions is null || ReferenceEquals(label.Region(regions), coastRegion);

    var settlements = all.Where(hit => hit.Label.Layer == "places").ToList();
    int Reach(MapLabel label) => label.KindDetail is { } detail && SettlementReachAbroad.TryGetValue(detail, out var reach)
            ? reach
            : label.Kind == "neighbourhood" ? 800 : 1_500;
    static bool IsTown(MapLabel label) => label.KindDetail is "city" or "town";
    static bool IsSingleHouse(MapLabel label) => label.KindDetail is "farm" or "isolated_dwelling";

    var big = settlements
            .Where(hit => IsTown(hit.Label) && hit.Metres <= Reach(hit.Label) && InRegion(hit.Label))
            .OrderBy(hit => hit.Metres / Reach(hit.Label))
            .Select(hit => hit.Label)
            .FirstOrDefault();
    var small = settlements
            .Where(hit => !IsTown(hit.Label) && !IsSingleHouse(hit.Label) && hit.Metres <= Reach(hit.Label) && InRegion(hit.Label))
            .OrderBy(hit => hit.Metres / Reach(hit.Label))
            .Select(hit => hit.Label)
            .FirstOrDefault();
    var town = big;
    if (town is null)
    {
      var far = settlements
              .Where(hit => hit.Label.KindDetail is "city" or "town" or "village" && InRegion(hit.Label))
              .OrderBy(hit => hit.Metres)
              .FirstOrDefault();
      town = far.Label is not null && far.Metres <= 6_000 ? far.Label : null;
    }

    // The island a position is on names the place when no town does.
    if (town is null)
    {
      town = all
              .Where(hit => hit.Label.Layer == "earth" && hit.Metres <= SpotReachAbroad.GetValueOrDefault(hit.Label.Kind))
              .OrderBy(hit => hit.Metres)
              .Select(hit => hit.Label)
              .FirstOrDefault();
    }

    // A town the map does not call a city, in the reach of a far better known city, is part of that city's
    // sprawl to everyone who was there: the Strip is Las Vegas, not the unincorporated town of Paradise.
    if (town is { KindDetail: "town", MinZoom: { } townZoom, Population: { } townPopulation } && labels is not null)
    {
      var city = labels.CitiesAround(lat, lon)
              .Where(hit => hit.Metres <= SprawlReachMetres && InRegion(hit.Label)
                      && hit.Label.MinZoom is { } cityZoom && cityZoom <= townZoom - SprawlZoomLead
                      && hit.Label.Population is { } cityPopulation && cityPopulation >= townPopulation * SprawlPopulationFactor)
              .OrderBy(hit => hit.Metres)
              .Select(hit => hit.Label)
              .FirstOrDefault();
      town = city ?? town;
    }

    // The named spot it is at: a beach, a bay, a peak, a ruin. It names the place before the village
    // does when the position is clearly at it, and is kept as the feature either way.
    var spotHit = all
            .Where(hit => hit.Label.Layer == "pois" && hit.Metres <= SpotReachAbroad.GetValueOrDefault(hit.Label.Kind))
            .OrderBy(hit => (hit.Metres / SpotReachAbroad[hit.Label.Kind]) + (WideAreas.Contains(hit.Label.Kind) ? WideAreaPenalty : 0))
            .FirstOrDefault();
    var spot = spotHit.Label;
    var spotClose = spot is not null && spotHit.Metres / SpotReachAbroad[spot.Kind] <= SpotCloseShare;
    var townName = town?.DisplayName;
    var localLabel = small;
    var how = small?.KindDetail;
    if (spot is not null && (spotClose || localLabel is null) && spot.DisplayName != townName)
    {
      localLabel = spot;
      how = spot.Kind;
    }

    // Nothing close: the nearest settlement or named spot within 4 km, rather than no name.
    if (localLabel is null && town is null)
    {
      var any = all
              .Where(hit => hit.Label.Layer != "earth" && !IsSingleHouse(hit.Label) && hit.Metres <= 4_000 && InRegion(hit.Label))
              .OrderBy(hit => hit.Metres)
              .FirstOrDefault();
      if (any.Label is not null)
      {
        localLabel = any.Label;
        how = "nearest";
      }
    }

    var local = localLabel is not null && localLabel.DisplayName != townName ? localLabel.DisplayName : null;
    var airport = Airport(lat, lon);
    if (airport is { } at)
    {
      local = at.Name;
      how = "airport";
    }

    var countyName = coastRegion?.Name;
    var countryCode = coastRegion?.CountryCode;
    var countryName = coastRegion is null ? null : countries.Name(countryCode) ?? coastRegion.CountryName;
    var name = airport is { } named ? named.Name : NameOf(local, townName, countyName);
    if (name is null)
    {
      return UnnamedArea(lat, lon);
    }

    var entities = new List<PlaceEntity>();
    string? parent = null;
    if (countryName is not null)
    {
      var countryId = countryCode is not null ? $"country:{countryCode}" : $"country-name:{countryName}";
      var point = countries.Point(countryCode);
      entities.Add(new PlaceEntity(countryId, PlaceLevels.Country, countryName, null, countryCode, point?.Lat, point?.Lon));
      parent = countryId;
    }

    if (coastRegion is not null)
    {
      var id = $"admin1:{coastRegion.Code}";
      entities.Add(new PlaceEntity(id, PlaceLevels.County, coastRegion.Name, parent, countryCode, Finite(coastRegion.Lat), Finite(coastRegion.Lon)));
      parent = id;
    }

    if (town is not null)
    {
      var id = parent is null ? town.SourceId : $"{parent}/{town.SourceId}";
      entities.Add(new PlaceEntity(id, PlaceLevels.Town, town.DisplayName, parent, countryCode, town.Lat, town.Lon));
      parent = id;
    }

    if (airport is { } airportPlace)
    {
      entities.Add(new PlaceEntity(parent is null ? airportPlace.Key : $"{parent}/{airportPlace.Key}", PlaceLevels.Local, airportPlace.Name, parent, countryCode, airportPlace.Lat, airportPlace.Lon));
    }
    else if (local is not null)
    {
      var id = parent is null ? localLabel!.SourceId : $"{parent}/{localLabel!.SourceId}";
      entities.Add(new PlaceEntity(id, PlaceLevels.Local, local, parent, countryCode, localLabel.Lat, localLabel.Lon));
    }

    return new PlaceNaming(
            entities[^1].Id,
            name,
            local,
            townName,
            countyName,
            countryName ?? UnnamedCountry,
            countryCode,
            null,
            airport is { } airportFeature ? new PlaceFeature(airportFeature.Name, "airport", airportFeature.Key)
                : spot is null ? null : new PlaceFeature(spot.DisplayName, FeatureKindAbroad.GetValueOrDefault(spot.Kind, spot.Kind.Replace('_', ' ')), spot.SourceId),
            how,
            false,
            entities);
  }

  /// <summary>
  /// The airport a position is at, as people name it: its English name when the map has one, with its code, as in
  /// "Oslo Airport, Gardermoen (OSL)"; null when the position is at none.
  /// </summary>
  private (string Name, string Key, double Lat, double Lon)? Airport(double lat, double lon)
  {
    if (labels?.AirportAround(lat, lon) is not { } hit)
    {
      return null;
    }

    var label = hit.Label;
    var name = label.EnglishName is { Length: > 0 } english && PlaceText.IsLatinText(english) ? english : label.DisplayName;
    return ($"{name} ({label.Code})", $"airport:{label.Code}", label.Lat, label.Lon);
  }

  /// <summary>
  /// Whether a post town is only a postal district of the municipality's own town ("Kristiansund N", "Oslo 2"): no more
  /// local than the municipality, so an island or village in it (Grip) is named by its own name instead.
  /// </summary>
  internal static bool IsPostalDistrictOf(string postTown, string? municipalityName) =>
      municipalityName is { Length: > 0 } municipality
      && postTown.Length > municipality.Length
      && postTown.StartsWith(municipality + " ", StringComparison.OrdinalIgnoreCase)
      && postTown[(municipality.Length + 1)..].Trim().Length <= 2;

  /// <summary>"Local, Municipality" when both exist and differ; else the local place, the municipality or the county alone.</summary>
  public static string? NameOf(string? local, string? town, string? county) =>
          local is not null && town is not null && local != town ? $"{local}, {town}" : local ?? town ?? county;

  private (double Lat, double Lon)? MunicipalityPoint(string municipalityNumber) =>
          municipalityPoints.TryGetValue(municipalityNumber, out var point) ? point : null;

  private (double Lat, double Lon)? CountyPoint(string? countyNumber) =>
          countyNumber is not null && countyPoints.TryGetValue(countyNumber, out var point) ? point : null;

  private static double? Finite(double value) => double.IsFinite(value) ? value : null;

  private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

  private static string Decimal1(double value)
  {
    var text = value.ToString("F1", CultureInfo.InvariantCulture);
    return text == "-0.0" ? "0.0" : text;
  }
}

/// <summary>
/// Names positions through a <see cref="PlaceNamer"/>, computing each distinct position once:
/// positions are rounded to <see cref="Decimals"/> decimal places (4 by default, about 11 m of
/// latitude) and named at the rounded position, so every position in one rounding cell shares one
/// answer whatever order they arrive in. Keeps at most <see cref="Capacity"/> answers.
/// </summary>
public sealed class PlaceNamingCache
{
  public const int DefaultDecimals = 4;
  public const int DefaultCapacity = 1_000_000;

  private readonly PlaceNamer namer;
  private readonly ConcurrentDictionary<(long Lat, long Lon), PlaceNaming?> answers = new();
  private readonly double scale;
  private int count;

  public PlaceNamingCache(PlaceNamer namer, int decimals = DefaultDecimals, int capacity = DefaultCapacity)
  {
    ArgumentOutOfRangeException.ThrowIfLessThan(decimals, 0);
    ArgumentOutOfRangeException.ThrowIfGreaterThan(decimals, 7);
    this.namer = namer;
    Decimals = decimals;
    Capacity = capacity;
    scale = Math.Pow(10, decimals);
  }

  public int Decimals { get; }
  public int Capacity { get; }
  public int Count => answers.Count;

  public PlaceNaming? Name(double lat, double lon)
  {
    if (!GeoMath.IsPosition(lat, lon))
    {
      return null;
    }

    var key = ((long)Math.Round(lat * scale, MidpointRounding.AwayFromZero), (long)Math.Round(lon * scale, MidpointRounding.AwayFromZero));
    if (answers.TryGetValue(key, out var known))
    {
      return known;
    }

    var answer = namer.Name(key.Item1 / scale, key.Item2 / scale);
    if (Interlocked.Increment(ref count) > Capacity)
    {
      answers.Clear();
      Interlocked.Exchange(ref count, 1);
    }

    answers.TryAdd(key, answer);
    return answer;
  }
}
