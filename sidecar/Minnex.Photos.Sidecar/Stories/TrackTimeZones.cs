namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// The time zone a track file's times take where the file names no zone of its own. At a position: the zone whose
/// area holds it (offline zone outlines, territorial waters included). At sea, where a route has no position on land
/// to take its zone from: the zone of the user's home at that month, else the nautical zone of the position. Without
/// a position: the zone the
/// import names, else the home zone, else the machine's zone. Without zone outlines, a position counts as unknown
/// and the import's zone or the machine's zone holds.
/// </summary>
internal sealed class TrackTimeZones
{
  private readonly Func<TimeZoneAreas?> areas;
  private readonly TimeZoneInfo? importZone;
  private readonly IReadOnlyList<HomePeriod> homes;
  private readonly TimeZoneInfo machineZone;

  /// <param name="areas">The zone outlines; called only when a position needs its zone, and may wait for them to load.</param>
  /// <param name="importZone">The zone the import names, or null.</param>
  /// <param name="homes">The home records of the user's own person.</param>
  public TrackTimeZones(Func<TimeZoneAreas?> areas, TimeZoneInfo? importZone, IReadOnlyList<HomePeriod> homes, TimeZoneInfo? machineZone = null)
  {
    this.areas = areas;
    this.importZone = importZone;
    this.homes = homes;
    this.machineZone = machineZone ?? TimeZoneInfo.Local;
  }

  /// <summary>True when the position lies in a zone's area; also true when no zone outlines are installed.</summary>
  public bool OnLand(GeoPoint position) => areas() is not { } zones || zones.LandZonesAt(position.Latitude, position.Longitude).Count > 0;

  /// <summary>The zone at a place and UTC time, by the rules above.</summary>
  public TimeZoneInfo ZoneAt(GeoPoint? position, DateTime utc)
  {
    var zones = position is null && importZone is not null ? null : areas();
    if (position is { } place && zones is not null)
    {
      if (zones.LandZonesAt(place.Latitude, place.Longitude) is [var land, ..] && StoryTimeZones.Find(land) is { } found)
      {
        return found;
      }

      return HomeZone(zones, utc) ??StoryTimeZones.Find(TimeZoneAreas.SeaZone(place.Longitude))!;
    }

    return importZone ?? (zones is null ? null : HomeZone(zones, utc)) ?? machineZone;
  }

  /// <summary>The offset in minutes at a place and UTC time.</summary>
  public int OffsetAt(GeoPoint? position, DateTime utc) =>
      (int)Math.Round(ZoneAt(position, utc).GetUtcOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).TotalMinutes);

  /// <summary>The IANA name of a zone, or null for a machine zone that has none.</summary>
  public static string? NameOf(TimeZoneInfo zone) =>
      zone.HasIanaId ? zone.Id : TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var iana) ? iana : null;

  private TimeZoneInfo? HomeZone(TimeZoneAreas zones, DateTime utc)
  {
    foreach (var home in homes)
    {
      if (home.Covers(utc.Year, utc.Month))
      {
        return StoryTimeZones.Find(zones.ZoneAt(home.Position.Latitude, home.Position.Longitude));
      }
    }

    return null;
  }
}
