using Minnex.Photos.Sidecar.People;
using Minnex.Photos.Sidecar.Stories;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>A home record or a workplace place a minnex item can be at (<c>item_at_places</c>).</summary>
internal readonly record struct AtPlace(string TargetKind, string TargetId, bool Inferred);

/// <summary>A place people go, an area or a spot the user named, with the radius its photos take it in.</summary>
/// <param name="RadiusMetres">Null for a spot without a radius: only the photos placed there take it.</param>
internal sealed record UserPlaceRecord(
    string Id,
    string Name,
    string Kind,
    double Latitude,
    double Longitude,
    double? RadiusMetres,
    string? Address,
    string? Town,
    string? Country);

/// <summary>
/// The user's records that decide whose place a photo was taken at and which user place names it:
/// home records with their periods (in the order they were made), workplace places counted in the
/// months any of the workplace's people worked there (then in workplace and place order), and user
/// places (a later one wins where they overlap). Read once per batch; the tables are small.
/// </summary>
internal sealed class PlaceRecords
{
  public const string HomeTarget = "home";
  public const string WorkplaceSiteTarget = "workplace_site";

  /// <summary>The radius of a home record of each kind when it has none, in metres.</summary>
  private static readonly Dictionary<string, double> HomeRadius = new(StringComparer.Ordinal)
  {
    ["home"] = 80,
    ["cabin"] = 150,
    ["work"] = 150,
    ["school"] = 200,
    ["other"] = 120,
  };

  private const double DefaultSiteRadius = 150;
  private const double DefaultVenueRadius = 60;
  private const double DefaultAreaRadius = 500;

  private readonly WhosePlaceTarget[] targets;
  private readonly (string Kind, string Id)[] targetKeys;
  private readonly UserPlaceRecord[] userPlaces;

  private PlaceRecords(WhosePlaceTarget[] targets, (string Kind, string Id)[] targetKeys, UserPlaceRecord[] userPlaces)
  {
    this.targets = targets;
    this.targetKeys = targetKeys;
    this.userPlaces = userPlaces;
  }

  public static PlaceRecords Empty { get; } = new([], [], []);

  public IReadOnlyList<WhosePlaceTarget> Targets => targets;

  public IReadOnlyList<(string Kind, string Id)> TargetKeys => targetKeys;

  public IReadOnlyList<UserPlaceRecord> UserPlaces => userPlaces;

  public UserPlaceRecord? FindUserPlace(string id) => Array.Find(userPlaces, place => place.Id == id);

  public static PlaceRecords Load(SqliteConnection connection, SqliteTransaction? transaction = null)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var targets = new List<WhosePlaceTarget>();
    var keys = new List<(string Kind, string Id)>();

    var homeStays = new Dictionary<string, List<(int? From, int? To)>>(StringComparer.Ordinal);
    command.CommandText = "SELECT home_id, from_month, to_month FROM home_stays WHERE state = 'active' AND home_id IS NOT NULL ORDER BY created_at, id;";
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        var homeId = reader.GetString(0);
        if (!homeStays.TryGetValue(homeId, out var list))
        {
          list = [];
          homeStays[homeId] = list;
        }

        list.Add((MonthNumber.Parse(MonthNumber.Start(reader.IsDBNull(1) ? null : reader.GetString(1))), MonthNumber.Parse(MonthNumber.End(reader.IsDBNull(2) ? null : reader.GetString(2)))));
      }
    }

    command.CommandText = """
        SELECT id, kind, latitude, longitude, radius_m
        FROM homes
        WHERE state = 'active' AND latitude IS NOT NULL AND longitude IS NOT NULL
        ORDER BY created_at, id;
        """;
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        var homeId = reader.GetString(0);
        targets.Add(new WhosePlaceTarget(
            targets.Count,
            IsWorkplaceSite: false,
            reader.GetDouble(2),
            reader.GetDouble(3),
            HomeRadiusOf(reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(4) ? null : reader.GetDouble(4)),
            Stints: homeStays.GetValueOrDefault(homeId) ?? []));
        keys.Add((HomeTarget, homeId));
      }
    }

    var stints = new Dictionary<string, List<(int? From, int? To)>>(StringComparer.Ordinal);
    command.CommandText = "SELECT workplace_id, from_month, to_month FROM workplace_stints WHERE state = 'active' AND workplace_id IS NOT NULL;";
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        var workplace = reader.GetString(0);
        if (!stints.TryGetValue(workplace, out var list))
        {
          list = [];
          stints[workplace] = list;
        }

        list.Add((MonthNumber.Parse(MonthNumber.Start(reader.IsDBNull(1) ? null : reader.GetString(1))), MonthNumber.Parse(MonthNumber.End(reader.IsDBNull(2) ? null : reader.GetString(2)))));
      }
    }

    command.CommandText = """
        SELECT site.id, site.workplace_id, site.latitude, site.longitude, site.radius_m
        FROM workplace_sites AS site
        INNER JOIN workplaces AS workplace ON workplace.id = site.workplace_id AND workplace.state = 'active'
        WHERE site.state = 'active' AND site.latitude IS NOT NULL AND site.longitude IS NOT NULL
        ORDER BY workplace.created_at, workplace.id, site.created_at, site.id;
        """;
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        targets.Add(new WhosePlaceTarget(
            targets.Count,
            IsWorkplaceSite: true,
            reader.GetDouble(2),
            reader.GetDouble(3),
            SiteRadiusOf(reader.IsDBNull(4) ? null : reader.GetDouble(4)),
            Stints: stints.GetValueOrDefault(reader.GetString(1))));
        keys.Add((WorkplaceSiteTarget, reader.GetString(0)));
      }
    }

    var places = new List<UserPlaceRecord>();
    command.CommandText = """
        SELECT id, name, kind, latitude, longitude, radius_m, address, town, country
        FROM user_places
        WHERE state = 'active' AND latitude IS NOT NULL AND longitude IS NOT NULL
        ORDER BY created_at, id;
        """;
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        var kind = reader.IsDBNull(2) ? "other" : reader.GetString(2);
        places.Add(new UserPlaceRecord(
            reader.GetString(0),
            reader.IsDBNull(1) || reader.GetString(1).Length == 0 ? "Place" : reader.GetString(1),
            kind,
            reader.GetDouble(3),
            reader.GetDouble(4),
            UserPlaceRadiusOf(kind, reader.IsDBNull(5) ? null : reader.GetDouble(5)),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8)));
      }
    }

    return new PlaceRecords([.. targets], [.. keys], [.. places]);
  }

  /// <summary>The radius a home record takes its photos in: its own, else the one of its kind.</summary>
  internal static double HomeRadiusOf(string? kind, double? radius) => radius ?? HomeRadius.GetValueOrDefault(kind ?? "home", 80);

  /// <summary>The radius a workplace's place takes its photos in: its own, else the one of an office.</summary>
  internal static double SiteRadiusOf(double? radius) => radius ?? DefaultSiteRadius;

  /// <summary>The radius a user place takes its photos in: its own, else the one of its kind; null for a spot without one.</summary>
  internal static double? UserPlaceRadiusOf(string? kind, double? radius) => radius ?? (kind ?? "other") switch
  {
    "spot" => null,
    "area" => DefaultAreaRadius,
    _ => DefaultVenueRadius,
  };

  /// <summary>
  /// The home records and workplace places a location was taken at in <paramref name="month"/>, in
  /// check order. A saved image's inferred place, or an item without a month, is at none.
  /// </summary>
  public IReadOnlyList<AtPlace> AtPlaces(EffectiveLocation? location, int? month)
  {
    if (location is null || location.ContextOnly || month is not { } itemMonth || targets.Length == 0)
    {
      return [];
    }

    List<AtPlace>? result = null;
    for (var index = 0; index < targets.Length; index++)
    {
      var target = targets[index];
      if (target.CoversMonth(itemMonth)
          && GeoDistance.Metres(location.Position.Latitude, location.Position.Longitude, target.Latitude, target.Longitude) <= target.RadiusM)
      {
        result ??= [];
        result.Add(new AtPlace(targetKeys[index].Kind, targetKeys[index].Id, !location.OwnPosition));
      }
    }

    return result is null ? [] : result;
  }

  /// <summary>
  /// The user place an own position takes: the last saved one whose radius holds it. Inferred places
  /// never take a user place's name.
  /// </summary>
  public UserPlaceRecord? UserPlaceAt(EffectiveLocation location)
  {
    if (!location.OwnPosition)
    {
      return null;
    }

    for (var index = userPlaces.Length - 1; index >= 0; index--)
    {
      var place = userPlaces[index];
      if (place.RadiusMetres is { } radius
          && GeoDistance.Metres(location.Position.Latitude, location.Position.Longitude, place.Latitude, place.Longitude) <= radius)
      {
        return place;
      }
    }

    return null;
  }
}
