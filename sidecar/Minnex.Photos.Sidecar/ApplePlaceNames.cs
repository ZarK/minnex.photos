using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Minnex.Photos.Sidecar;

/// <summary>A named spot in Apple Photos' place names: <c>venue</c>, <c>landmark</c>, <c>area</c>, <c>place</c> or <c>water</c>.</summary>
internal sealed record ApplePlaceFeature(string Name, string Kind);

/// <summary>
/// The place names Apple Photos has for a photo, as its osxphotos record gives them (<c>place</c> and <c>search_info</c>): the
/// country, region, city and district, the named spots (venues, landmarks, areas of interest, water), and the address text. They
/// are in the language of the person's Apple Photos. A record that has no names gives none.
/// </summary>
internal sealed record ApplePlaceNames(
    string? Country,
    string? CountryCode,
    string? Region,
    string? City,
    string? District,
    IReadOnlyList<ApplePlaceFeature> Features,
    string? Address,
    string? Text,
    string Source = PlaceNameSource.Apple)
{
  /// <summary>A specific named land spot in the metadata (venue, landmark, area or place — never water).</summary>
  public ApplePlaceFeature? LandSpot => Features.FirstOrDefault(feature => feature.Kind != "water");

  /// <summary>A water feature in the metadata (body of water, inland water or ocean).</summary>
  public ApplePlaceFeature? WaterSpot => Features.FirstOrDefault(feature => feature.Kind == "water");

  /// <summary>The spot that names the place: a venue, landmark or area first, then water.</summary>
  public ApplePlaceFeature? Spot => LandSpot ?? WaterSpot;

  /// <summary>The local place name: for a file, its own local place; for Apple Photos, a land spot else its district (never water ahead of land).</summary>
  public string? LocalName => Source == PlaceNameSource.File ? District : LandSpot?.Name ?? District;

  /// <summary>What the names are, so a photo whose names did not change is not named again.</summary>
  public string Signature => string.Join(
      '|',
      new[] { Source, Country, CountryCode, Region, City, District, Address }.Select(part => part ?? string.Empty)
          .Concat(Features.Select(feature => $"{feature.Kind}:{feature.Name}")));

  /// <summary>The place names read from a photo's file or XMP sidecar, with source <see cref="PlaceNameSource.File"/>.</summary>
  public static ApplePlaceNames From(FilePlaceNames names)
  {
    var (country, countryCode, county, town, local, feature) = names;
    return new(
        country,
        countryCode,
        county,
        town,
        local,
        feature is not null ? [new ApplePlaceFeature(feature, "place")] : [],
        null,
        null,
        PlaceNameSource.File);
  }

  /// <summary>The names in an osxphotos record's <c>place</c> and <c>search_info</c> values (JSON text; either may be null), or none.</summary>
  public static ApplePlaceNames? Read(string? placeJson, string? searchInfoJson)
  {
    using var place = Parse(placeJson);
    using var search = Parse(searchInfoJson);
    var placeRoot = place?.RootElement ?? default;
    var searchRoot = search?.RootElement ?? default;
    var address = Object(placeRoot, "address");
    var names = Object(placeRoot, "names");

    var city = Str(address, "city") ?? First(names, "city") ?? Str(searchRoot, "city");
    var country = Str(address, "country") ?? First(names, "country") ?? Str(searchRoot, "country");
    var code = (Str(placeRoot, "country_code") ?? Str(address, "iso_country_code"))?.ToUpperInvariant();
    var region = RegionOf(Str(address, "state_province"), city, names, searchRoot);
    var district = Str(address, "sub_locality") ?? First(names, "additional_city_info") ?? First(searchRoot, "neighborhoods");

    // Spots in the order people name a place by: a venue, a landmark, an area of interest, any other named place, then water.
    var features = new List<ApplePlaceFeature>();
    var seen = new HashSet<string>(StringComparer.Ordinal);
    void Add(string kind, IEnumerable<string> values)
    {
      foreach (var value in values)
      {
        if (seen.Add(Normalized(value)))
        {
          features.Add(new ApplePlaceFeature(value, kind));
        }
      }
    }

    var water = All(names, "body_of_water").Concat(All(names, "inland_water")).Concat(All(names, "ocean")).Concat(All(searchRoot, "bodies_of_water")).ToList();
    var waterNames = water.Select(Normalized).ToHashSet(StringComparer.Ordinal);
    Add("venue", All(searchRoot, "venues"));
    Add("landmark", All(searchRoot, "landmarks"));
    Add("area", All(names, "area_of_interest").Concat(All(searchRoot, "areas_of_interest")));
    // Apple lists a body of water among a photo's place names too: it is water, not another kind of place.
    Add("place", All(searchRoot, "place_names").Where(name => !waterNames.Contains(Normalized(name))));
    Add("water", water);

    var addressText = Str(placeRoot, "address_str");
    var text = Str(placeRoot, "name");
    if (country is null && region is null && city is null && district is null && features.Count == 0 && addressText is null)
    {
      return null;
    }

    return new ApplePlaceNames(country, code, region, city, district, features, addressText, text);
  }

  /// <summary>
  /// The state or region. Apple writes an abbreviation in the address (SA) and sometimes puts the region name second in the city's
  /// names (South Australia); a long name of the address is used as it is.
  /// </summary>
  private static string? RegionOf(string? fromAddress, string? city, JsonElement names, JsonElement search)
  {
    var abbreviation = fromAddress is { Length: <= 3 } && fromAddress.All(char.IsUpper);
    if (fromAddress is not null && !abbreviation)
    {
      return fromAddress;
    }

    var second = All(names, "city").Skip(1).FirstOrDefault();
    if (second is not null && !Same(second, city))
    {
      return second;
    }

    var state = Str(search, "state");
    return state is not null && !Same(state, city) ? state : fromAddress;
  }

  /// <summary>The name without case, accents, spaces and punctuation, so spellings of one name compare equal.</summary>
  public static string Normalized(string? value)
  {
    if (string.IsNullOrWhiteSpace(value))
    {
      return string.Empty;
    }

    var builder = new StringBuilder(value.Length);
    foreach (var character in value.Normalize(NormalizationForm.FormD))
    {
      if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark && char.IsLetterOrDigit(character))
      {
        builder.Append(char.ToLowerInvariant(character));
      }
    }

    return builder.ToString();
  }

  /// <summary>Whether two place names are the same name: equal as <see cref="Normalized"/>, or one is the other followed by a word ("Kristiansund N").</summary>
  public static bool Same(string? first, string? second)
  {
    var a = Normalized(first);
    var b = Normalized(second);
    if (a.Length == 0 || b.Length == 0)
    {
      return false;
    }

    return a == b || WordPrefix(first, second) || WordPrefix(second, first);
  }

  private static bool WordPrefix(string? longer, string? shorter) =>
      longer is not null && shorter is not null && shorter.Length > 0
      && longer.Length > shorter.Length
      && longer.StartsWith(shorter, StringComparison.OrdinalIgnoreCase)
      && char.IsWhiteSpace(longer[shorter.Length]);

  private static JsonDocument? Parse(string? json)
  {
    if (string.IsNullOrWhiteSpace(json))
    {
      return null;
    }

    try
    {
      return JsonDocument.Parse(json);
    }
    catch (JsonException)
    {
      return null;
    }
  }

  private static JsonElement Object(JsonElement parent, string name) =>
      parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : default;

  private static string? Str(JsonElement parent, string name) =>
      parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text)
          ? text.Trim()
          : null;

  private static IEnumerable<string> All(JsonElement parent, string name)
  {
    if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
    {
      return [];
    }

    return value.EnumerateArray()
        .Where(element => element.ValueKind == JsonValueKind.String)
        .Select(element => element.GetString()!.Trim())
        .Where(text => text.Length > 0)
        .ToList();
  }

  private static string? First(JsonElement parent, string name) => All(parent, name).FirstOrDefault();
}
