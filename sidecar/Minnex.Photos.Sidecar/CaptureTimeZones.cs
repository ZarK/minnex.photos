using System.Globalization;
using Minnex.Photos.Sidecar.Stories;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// A capture time read in the time zone of the place it was taken. A moment written in UTC (a video's QuickTime
/// date, a file time) becomes the wall-clock time of that zone at that moment, with its offset. A wall-clock time
/// written without an offset takes the zone's offset at that local time. A time with a written offset keeps it.
/// The zone of a minnex item is the zone at its effective location (<see cref="TimeZoneAreas"/>), kept in
/// <c>item_time_zones</c> and named in its provenance as <c>timeZone</c>.
/// </summary>
internal static class CaptureTimeZones
{
  private static readonly string[] LocalFormats = ["yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd HH:mm:ss"];

  /// <summary>
  /// The capture time in the zone: <paramref name="utc"/> says the time's clock is UTC. Only a moment
  /// (<c>datetime</c>) changes; a day, a rough date or a time the zone does not know stays as it is.
  /// </summary>
  public static FusedCaptureTime Apply(FusedCaptureTime time, string zone, bool utc)
  {
    if (time.Precision != CapturePrecision.Datetime || time.Local is not { Length: >= 19 } local || !TryLocal(local[..19], out var clock))
    {
      return time;
    }

    if (utc)
    {
      if (StoryTimeZones.OffsetMinutes(zone, clock) is not { } offset)
      {
        return time;
      }

      var shifted = clock.AddMinutes(offset).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) + local[19..];
      return time with { Local = shifted, OffsetMinutes = offset, SortKey = MinnexItemFusion.SortKeyOf(shifted, time.Precision) };
    }

    return time.OffsetMinutes is null && OffsetOfLocal(zone, clock) is { } derived ? time with { OffsetMinutes = derived } : time;
  }

  /// <summary>The offset of a zone at a wall-clock time; a time the zone skipped or passed twice takes the standard offset.</summary>
  public static int? OffsetOfLocal(string zone, DateTime local) =>
      StoryTimeZones.ToUtc(zone, local) is { } utc ? (int)Math.Round((DateTime.SpecifyKind(local, DateTimeKind.Utc) - utc).TotalMinutes) : null;

  /// <summary>
  /// Asks for the time-zone derivation of every minnex item with a place and a moment that was fused while the zone
  /// outlines were not loaded yet: its moment has no offset, or is on the UTC clock, and it has no zone.
  /// Returns how many items it asks for.
  /// </summary>
  public static int RequestUnzoned(SqliteConnection connection, EngineDerivationRequests requests)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(requests);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT minnex_item_id FROM effective_values
        WHERE latitude IS NOT NULL AND longitude IS NOT NULL AND location_stand_in = 0
          AND captured_at_precision = 'datetime' AND (captured_at_offset IS NULL OR captured_at_offset = 0)
          AND NOT EXISTS (SELECT 1 FROM item_time_zones AS zone WHERE zone.minnex_item_id = effective_values.minnex_item_id)
        ORDER BY minnex_item_id;
        """;
    var items = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        items.Add(reader.GetString(0));
      }
    }

    if (items.Count > 0)
    {
      requests.Request(EngineDerivationRequests.TimeZone, items, EngineReason.ForLibrary(EngineDerivationRequests.TimeZone));
    }

    return items.Count;
  }

  private static bool TryLocal(string text, out DateTime local) =>
      DateTime.TryParseExact(text, LocalFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out local);
}
