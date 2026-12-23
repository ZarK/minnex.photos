using System.Collections.Concurrent;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// Where the calendars of special days apply: the home country's subdivision on a date, the subdivision a minnex
/// item's places lie in, and the names of subdivisions.
/// </summary>
public interface ICalendarRegions
{
  /// <summary>The subdivision of the home country whose days count as home on a date, or null for its national days only.</summary>
  string? HomeSubdivision(DateOnly date);

  /// <summary>The subdivision of <paramref name="country"/> that the places (finest first) lie in, or null.</summary>
  string? SubdivisionOfPlaces(IReadOnlyList<string>? placeIds, string country);

  /// <summary>The name of a subdivision, or null for an unknown code.</summary>
  string? SubdivisionName(string country, string code);
}

/// <summary>
/// Finds the calendar-pack subdivision of a position in a country, from the region of the position
/// (<see cref="IRegionLookup"/>). In Norway it is the county of the nearest address in the address register (the first
/// two digits of its municipality number are the county number); elsewhere, and in Norway without the register, the
/// admin-1 region that holds the position, through the pack's table from admin-1 regions to subdivisions. Answers are
/// kept per position.
/// </summary>
public sealed class CalendarRegions
{
  /// <summary>How far the nearest Norwegian address may be from a home for its county to count.</summary>
  public const double NearestAddressMetres = 5_000;

  private readonly Lazy<CalendarPack> pack;
  private readonly Func<double, double, string?>? norwegianMunicipality;
  private readonly Func<double, double, string?>? admin1Code;
  private readonly ConcurrentDictionary<(string Country, double Lat, double Lon), string?> found = new();

  /// <param name="pack">The calendar pack; null uses the shipped one.</param>
  /// <param name="norwegianMunicipality">The municipality number of the nearest Norwegian address to a position, or null.</param>
  /// <param name="admin1Code">The Natural Earth adm1_code of the region at (or just off the coast of) a position, or null.</param>
  /// <param name="lookup">The region lookup the two functions read, which the school calendar also uses for the user's homes.</param>
  public CalendarRegions(CalendarPack? pack = null, Func<double, double, string?>? norwegianMunicipality = null, Func<double, double, string?>? admin1Code = null, IRegionLookup? lookup = null)
  {
    this.pack = pack is null ? new Lazy<CalendarPack>(() => CalendarPack.Shipped) : new Lazy<CalendarPack>(pack);
    this.norwegianMunicipality = norwegianMunicipality;
    this.admin1Code = admin1Code;
    Lookup = lookup;
  }

  public CalendarPack Pack => pack.Value;

  /// <summary>The region lookup these regions read, or null when they were given as functions.</summary>
  public IRegionLookup? Lookup { get; }

  /// <summary>Regions from the offline geodata: the address register for Norway and the admin-1 outlines elsewhere.</summary>
  public static CalendarRegions FromGeodata(GeodataService geodata)
  {
    ArgumentNullException.ThrowIfNull(geodata);
    return FromLookup(new GeodataRegionLookup(geodata));
  }

  /// <summary>Regions from a region lookup: its Norwegian municipality numbers and its admin-1 regions.</summary>
  public static CalendarRegions FromLookup(IRegionLookup lookup, CalendarPack? pack = null)
  {
    ArgumentNullException.ThrowIfNull(lookup);
    return new CalendarRegions(
        pack,
        (lat, lon) => lookup.RegionOf(lat, lon)?.Municipality is { Length: 7 } municipality && municipality.StartsWith("NO-", StringComparison.Ordinal) ? municipality[3..] : null,
        (lat, lon) => lookup.RegionOf(lat, lon)?.Admin1,
        lookup);
  }

  /// <summary>The subdivision of <paramref name="country"/> at a position, or null when it lies in none of them (or elsewhere).</summary>
  public string? SubdivisionAt(string country, double lat, double lon) =>
      found.GetOrAdd((country, Math.Round(lat, 5), Math.Round(lon, 5)), key => Find(key.Country, key.Lat, key.Lon));

  private string? Find(string country, double lat, double lon)
  {
    if (country == "NO" && norwegianMunicipality?.Invoke(lat, lon) is { Length: 4 } municipality && Pack.HasSubdivision("NO", municipality[..2]))
    {
      return municipality[..2];
    }

    return admin1Code?.Invoke(lat, lon) is { } code && Pack.Admin1(code) is { } region && region.Country == country ? region.Subdivision : null;
  }
}

/// <summary>
/// The calendar regions of one library: the home region chosen in Settings, else the subdivision of the user's own
/// home that covers the date, else the pack's default for the home country (the region of its capital).
/// </summary>
internal sealed class LibraryCalendarRegions : ICalendarRegions
{
  private readonly CalendarPack pack;
  private readonly string? homeCountry;
  private readonly string? chosen;
  private readonly IReadOnlyList<(HomePeriod Period, string? Subdivision)> homes;

  public LibraryCalendarRegions(CalendarPack pack, string? homeCountry, string? homeRegionSetting, IReadOnlyList<HomePeriod> homes, CalendarRegions? regions)
  {
    this.pack = pack;
    this.homeCountry = homeCountry;
    chosen = homeCountry is not null && ChosenCode(homeRegionSetting, homeCountry) is { } code && pack.HasSubdivision(homeCountry, code) ? code : null;
    this.homes = homeCountry is null || regions is null || chosen is not null
        ? []
        : homes.Select(home => (home, regions.SubdivisionAt(homeCountry, home.Position.Latitude, home.Position.Longitude))).ToArray();
  }

  /// <summary>The subdivision code of a Settings value "&lt;country&gt;-&lt;code&gt;" when it names that country.</summary>
  public static string? ChosenCode(string? setting, string country) =>
      setting is { Length: > 3 } && setting[2] == '-' && setting.StartsWith(country, StringComparison.Ordinal) ? setting[3..] : null;

  public string? HomeSubdivision(DateOnly date)
  {
    if (homeCountry is null)
    {
      return null;
    }

    if (chosen is not null)
    {
      return chosen;
    }

    foreach (var (period, subdivision) in homes)
    {
      if (period.Covers(date.Year, date.Month))
      {
        return subdivision ?? pack.DefaultSubdivision(homeCountry);
      }
    }

    return pack.DefaultSubdivision(homeCountry);
  }

  public string? SubdivisionOfPlaces(IReadOnlyList<string>? placeIds, string country)
  {
    foreach (var id in placeIds ?? [])
    {
      if (pack.SubdivisionOfPlace(id, country) is { } subdivision)
      {
        return subdivision;
      }
    }

    return null;
  }

  public string? SubdivisionName(string country, string code) => pack.SubdivisionName(country, code);
}
