using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// Offsets from UTC through the IANA time-zone database the runtime carries, with the full daylight-saving
/// rules of the zone at the date. Offsets are never approximated with fixed daylight-saving rules. A zone the
/// runtime does not know (a zone newer than its database) takes a zone that has kept the same clocks since 1970
/// (<see cref="TimeZoneNameGroups"/>); the nautical zones <c>Etc/GMT±N</c> are fixed offsets.
/// </summary>
public static class StoryTimeZones
{
  private static readonly ConcurrentDictionary<string, TimeZoneInfo?> Found = new(StringComparer.Ordinal);
  private static TimeZoneNameGroups? groups;

  /// <summary>
  /// The zones that have kept the same clocks since 1970, which a zone the runtime does not know falls back to.
  /// Set when the geodata's zone names load; null leaves unknown zones unknown.
  /// </summary>
  public static TimeZoneNameGroups? NameGroups
  {
    get => Volatile.Read(ref groups);
    set
    {
      Volatile.Write(ref groups, value);
      Found.Clear();
    }
  }

  /// <summary>
  /// The offset in minutes of <paramref name="zoneId"/> (an IANA id such as <c>Europe/Oslo</c>) at the UTC
  /// time; null when the zone is not known to the runtime.
  /// </summary>
  public static int? OffsetMinutes(string? zoneId, DateTime utc)
  {
    if (Find(zoneId) is not { } zone)
    {
      return null;
    }

    var instant = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
    return (int)Math.Round(zone.GetUtcOffset(instant).TotalMinutes);
  }

  /// <summary>
  /// The UTC time of a wall-clock time in a zone. A wall-clock time that the zone skipped (the spring
  /// daylight-saving gap) or passed twice (the autumn overlap) takes the zone's standard offset.
  /// </summary>
  public static DateTime? ToUtc(string? zoneId, DateTime local)
  {
    if (Find(zoneId) is not { } zone)
    {
      return null;
    }

    var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
    if (zone.IsInvalidTime(unspecified) || zone.IsAmbiguousTime(unspecified))
    {
      return DateTime.SpecifyKind(unspecified - zone.BaseUtcOffset, DateTimeKind.Utc);
    }

    return TimeZoneInfo.ConvertTimeToUtc(unspecified, zone);
  }

  public static TimeZoneInfo? Find(string? zoneId)
  {
    if (string.IsNullOrWhiteSpace(zoneId))
    {
      return null;
    }

    return Found.GetOrAdd(zoneId.Trim(), static id =>
    {
      if (Nautical(id) is { } fixedZone)
      {
        return fixedZone;
      }

      if (System(id) is { } known)
      {
        return known;
      }

      foreach (var alternative in Volatile.Read(ref groups)?.Alternatives(id) ?? [])
      {
        if (System(alternative) is { } same)
        {
          return same;
        }
      }

      return null;
    });
  }

  private static TimeZoneInfo? System(string id)
  {
    try
    {
      return TimeZoneInfo.FindSystemTimeZoneById(id);
    }
    catch (TimeZoneNotFoundException)
    {
      return null;
    }
    catch (InvalidTimeZoneException)
    {
      return null;
    }
  }

  /// <summary>
  /// <c>Etc/GMT</c>, <c>Etc/UTC</c> and <c>Etc/GMT±N</c> as fixed offsets (the sign is POSIX's: <c>Etc/GMT+3</c> is
  /// UTC−3). The runtime may map them to a regional zone that once had daylight saving, so they are built here.
  /// </summary>
  private static TimeZoneInfo? Nautical(string id)
  {
    if (id is "Etc/GMT" or "Etc/UTC" or "Etc/UCT" or "Etc/Zulu" or "Etc/Universal" or "Etc/Greenwich" or "Etc/GMT0" or "Etc/GMT+0" or "Etc/GMT-0")
    {
      return TimeZoneInfo.CreateCustomTimeZone(id, TimeSpan.Zero, id, id);
    }

    if (id.Length is 9 or 10 && id.StartsWith("Etc/GMT", StringComparison.Ordinal) && id[7] is '+' or '-'
        && int.TryParse(id.AsSpan(8), NumberStyles.None, CultureInfo.InvariantCulture, out var hours) && hours is >= 1 and <= 14)
    {
      return TimeZoneInfo.CreateCustomTimeZone(id, TimeSpan.FromHours(id[7] == '+' ? -hours : hours), id, id);
    }

    return null;
  }
}

/// <summary>
/// timezone-boundary-builder's timezone-names-1970.json: each zone that stands for a group, with every zone that has
/// kept the same clocks as it since 1970. A zone the runtime does not know can take another zone of its group.
/// </summary>
public sealed class TimeZoneNameGroups
{
  public const string FileName = "timezone-names-1970.json";

  private readonly Dictionary<string, string[]> groupOf = new(StringComparer.Ordinal);

  /// <summary>The groups the engine ships with.</summary>
  public static TimeZoneNameGroups Shipped { get; } = LoadShipped();

  private static TimeZoneNameGroups LoadShipped()
  {
    using var stream = typeof(TimeZoneNameGroups).Assembly.GetManifestResourceStream(FileName)!;
    using var copy = new MemoryStream();
    stream.CopyTo(copy);
    return Parse(copy.ToArray());
  }

  public static TimeZoneNameGroups Parse(byte[] json)
  {
    var names = new TimeZoneNameGroups();
    using var document = JsonDocument.Parse(json);
    if (document.RootElement.ValueKind != JsonValueKind.Object)
    {
      throw new JsonException("The zone name groups must be an object.");
    }

    foreach (var group in document.RootElement.EnumerateObject())
    {
      var members = group.Value.ValueKind == JsonValueKind.Array
          ? group.Value.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()!).ToList()
          : [];
      string[] ordered = [group.Name, .. members.Where(member => member != group.Name)];
      foreach (var member in ordered)
      {
        names.groupOf.TryAdd(member, ordered);
      }
    }

    return names;
  }

  /// <summary>The number of zones in a group.</summary>
  public int Count => groupOf.Count;

  /// <summary>The other zones of a zone's group: the zone standing for the group first; empty when it has none.</summary>
  public IEnumerable<string> Alternatives(string zone) =>
      groupOf.TryGetValue(zone, out var group) ? group.Where(member => member != zone) : [];
}
