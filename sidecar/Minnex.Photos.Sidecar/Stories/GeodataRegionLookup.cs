using System.Collections.Concurrent;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// The region a position lies in, from the offline geodata: in Norway the municipality and county
/// from the Kartverket address register (the first two digits of the four-digit municipality number
/// are the county), elsewhere Natural Earth's admin-1 region with its ISO 3166-2 code. Natural
/// Earth's Norwegian counties are those before 2020, so Norway needs the register. The geodata loads
/// in the background from startup; a lookup waits for it the way place naming does, and answers are
/// kept per position.
/// </summary>
internal sealed class GeodataRegionLookup : IRegionLookup
{
  /// <summary>How far the nearest address may be for a Norwegian position to take its municipality.</summary>
  public const double NorwayAddressMetres = 5_000;

  private readonly GeodataService geodata;
  private readonly ConcurrentDictionary<(long Lat, long Lon), PlaceRegion?> byPosition = new();

  public GeodataRegionLookup(GeodataService geodata)
  {
    this.geodata = geodata ?? throw new ArgumentNullException(nameof(geodata));
  }

  public PlaceRegion? RegionOf(double latitude, double longitude) =>
      byPosition.GetOrAdd(((long)Math.Round(latitude * 10_000), (long)Math.Round(longitude * 10_000)), _ => Resolve(latitude, longitude));

  private PlaceRegion? Resolve(double latitude, double longitude)
  {
    var region = geodata.Regions.GetAwaiter().GetResult()?.Nearby(latitude, longitude);
    var country = region?.CountryCode;
    if (country is null or PlaceNamer.NorwayCode)
    {
      var addresses = geodata.Addresses.GetAwaiter().GetResult();
      if (addresses?.Nearest(latitude, longitude, NorwayAddressMetres) is { } nearest
          && addresses.MunicipalityNumber(nearest.Row) is { Length: 4 } number)
      {
        return new PlaceRegion(PlaceNamer.NorwayCode, $"NO-{number[..2]}", $"NO-{number}", region?.Code);
      }

      if (country is not null)
      {
        return new PlaceRegion(country, null, null, region!.Code);
      }
    }

    return country is null ? null : new PlaceRegion(country, region!.Iso, null, region.Code);
  }
}
