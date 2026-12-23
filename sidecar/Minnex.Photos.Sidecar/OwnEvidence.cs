using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// What a photo knows of its own time and place that a date or an area given in bulk (a rough sort) never replaces: the one
/// rule of which time is evidence and which is a stamp. A time is evidence when the camera recorded the moment in a camera
/// file (<c>camera_moment</c>), when a look-alike copy lent its camera time, or when the file's name holds a date. A time from a
/// camera tag without a recorded moment, or from the file system, is a stamp when many photos without a recorded moment and
/// without a fraction of a second share it within a few minutes (<see cref="Stamps"/>): a copy or a scan session stamped them,
/// a camera could not have taken them so. A camera tag that is no stamp is kept too. A place is evidence when it is the GPS of
/// a file, a spot the user gave, or a place found from a route, a visit, the location history or a look-alike copy that is
/// more than context. The pile finder, the anchors of a sort, giving a sort's dates and places, and fusion all read this
/// rule; a date the user typed by hand beats all of it.
/// </summary>
internal static class OwnEvidence
{
  /// <summary>The fewest photos with one stamp, within <see cref="StampMinutes"/> minutes, that make a stamp.</summary>
  public const int LeastStamped = 30;

  /// <summary>How many minutes, the first and the last counted, a stamp may spread over.</summary>
  public const int StampMinutes = 3;

  /// <summary>A stamp: the first and the last minute it holds and how many photos say them.</summary>
  internal readonly record struct Stamp(DateTime From, DateTime To, int Count)
  {
    public bool Holds(DateTime minute) => minute >= From && minute <= To;
  }

  /// <summary>A photo's own time a bulk date keeps: the local time or day, its precision, and whether the user gave it by hand.</summary>
  internal readonly record struct OwnTime(string Local, string Precision, bool ByHand);

  /// <summary>
  /// An SQL condition on the effective values <paramref name="e"/> (an alias): the time is one that could be a stamp, a moment
  /// to the second from a camera tag or the file system, with no moment the camera recorded and no fraction of a second.
  /// </summary>
  public static string Stampable(string e) =>
      $"({e}.captured_at_precision = 'datetime' AND {e}.captured_at_local IS NOT NULL AND {e}.captured_at_source IN ('camera', 'sidecar', 'file_date') AND {e}.camera_moment IS NULL AND ({e}.subsecond IS NULL OR {e}.subsecond NOT GLOB '*[1-9]*'))";

  /// <summary>An SQL condition on the effective values <paramref name="e"/>: a time a camera recorded, a copy lent or a name holds.</summary>
  public static string Recorded(string e) =>
      $"({e}.camera_moment IS NOT NULL OR {e}.captured_at_source = 'copy' OR ({e}.captured_at_source = 'file_name' AND {e}.captured_at_precision IN ('datetime', 'date')))";

  /// <summary>
  /// Whether a photo's own time (what fusion gives it without the user's time) beats a date a rough sort gave it: a moment the
  /// camera recorded, a look-alike's camera time, a sidecar date, or a date in the file name.
  /// </summary>
  public static bool BeatsBulkDate(FusedCaptureTime own, bool recordedMoment) =>
      own.Local is not null
      && (own.Source == CaptureTimeSource.Copy
          || (own.Source is CaptureTimeSource.FileName or CaptureTimeSource.Sidecar && own.Precision is CapturePrecision.Datetime or CapturePrecision.Date)
          || (own.Source == CaptureTimeSource.Camera && recordedMoment));

  /// <summary>
  /// The stamps among minutes with their counts of stampable photos, in order of time: every window of at most
  /// <see cref="StampMinutes"/> minutes that holds <see cref="LeastStamped"/> photos or more, overlapping windows joined.
  /// </summary>
  public static List<Stamp> Stamps(IReadOnlyList<(DateTime Minute, int Count)> minutes)
  {
    var ordered = minutes.OrderBy(minute => minute.Minute).ToList();
    var stamps = new List<Stamp>();
    for (var start = 0; start < ordered.Count; start++)
    {
      var end = start;
      var count = 0;
      while (end < ordered.Count && (ordered[end].Minute - ordered[start].Minute).TotalMinutes < StampMinutes)
      {
        count += ordered[end].Count;
        end++;
      }

      if (count < LeastStamped)
      {
        continue;
      }

      // The window holds no minute it does not need: from its first to its last minute with photos.
      var from = ordered[start].Minute;
      var to = ordered[end - 1].Minute;
      if (stamps.Count > 0 && from <= stamps[^1].To.AddMinutes(1))
      {
        var last = stamps[^1];
        var joined = ordered.Where(minute => minute.Minute >= last.From && minute.Minute <= (to > last.To ? to : last.To)).Sum(minute => minute.Count);
        stamps[^1] = new Stamp(last.From, to > last.To ? to : last.To, joined);
      }
      else
      {
        stamps.Add(new Stamp(from, to, count));
      }
    }

    return stamps;
  }

  /// <summary>
  /// How many stampable photos that may show say each minute, over the whole library (no <paramref name="around"/>) or only in
  /// the minutes around the given ones: <see cref="StampMinutes"/> minutes before and after each. One grouped read either way.
  /// </summary>
  public static List<(DateTime Minute, int Count)> StampableMinutes(SqliteConnection connection, SqliteTransaction? transaction, IReadOnlyCollection<DateTime>? around = null)
  {
    var minutes = new List<(DateTime, int)>();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var (joins, condition) = ShownItems.Joined("e.minnex_item_id");
    if (around is null)
    {
      command.CommandText = $"""
          WITH kept_out(id) AS MATERIALIZED ({ShownItems.KeptOutSet})
          SELECT substr(e.captured_at_local, 1, 16), COUNT(*) FROM effective_values AS e
          {joins}
          WHERE {Stampable("e")} AND {condition}
          GROUP BY 1;
          """;
    }
    else
    {
      if (around.Count == 0)
      {
        return minutes;
      }

      // Each minute widened to the minutes a stamp holding it could reach, the overlapping ranges joined: one range read each through the index of the order.
      var ranges = new List<(long From, long To)>();
      foreach (var minute in around.Select(at => new DateTime(at.Year, at.Month, at.Day, at.Hour, at.Minute, 0, DateTimeKind.Unspecified)).Distinct().Order())
      {
        var from = CaptureSortKey.From(minute.AddMinutes(-(StampMinutes - 1)));
        var to = CaptureSortKey.From(minute.AddMinutes(StampMinutes)) - 1;
        if (ranges.Count > 0 && from <= ranges[^1].To + 1)
        {
          ranges[^1] = (ranges[^1].From, Math.Max(ranges[^1].To, to));
        }
        else
        {
          ranges.Add((from, to));
        }
      }

      command.CommandText = $"""
          WITH kept_out(id) AS MATERIALIZED ({ShownItems.KeptOutSet}),
               wanted(low, high) AS (SELECT json_extract(value, '$[0]'), json_extract(value, '$[1]') FROM json_each($ranges))
          SELECT substr(e.captured_at_local, 1, 16), COUNT(*) FROM wanted
          JOIN effective_values AS e ON e.captured_at_sort_key BETWEEN wanted.low AND wanted.high
          {joins}
          WHERE {Stampable("e")} AND {condition}
          GROUP BY 1;
          """;
      command.Parameters.AddWithValue("$ranges", JsonSerializer.Serialize(ranges.Select(range => new[] { range.From, range.To })));
    }

    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      if (Minute(reader.GetString(0)) is { } minute)
      {
        minutes.Add((minute, reader.GetInt32(1)));
      }
    }

    return minutes;
  }

  /// <summary>
  /// The own times of the minnex items among <paramref name="minnexItemIds"/> that a bulk date keeps: a time the user gave by
  /// hand (not one a rough sort gave; a rough one with its rough precision), a time that is <see cref="Recorded"/>, or a
  /// camera tag that is no stamp.
  /// </summary>
  public static Dictionary<string, OwnTime> OwnTimes(SqliteConnection connection, SqliteTransaction? transaction, IReadOnlyCollection<string> minnexItemIds)
  {
    var found = new Dictionary<string, OwnTime>(StringComparer.Ordinal);
    if (minnexItemIds.Count == 0)
    {
      return found;
    }

    // The user's own time is read from the intent, so it counts before fusion has run for it.
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = $"""
        SELECT wanted.value, t.kind, COALESCE(t.local_datetime, t.date, e.captured_at_local), t.precision,
               e.captured_at_local, e.captured_at_precision, COALESCE({Stampable("e")}, 0),
               e.captured_at_local IS NOT NULL AND e.captured_at_precision <> 'unknown'
                 AND ({Recorded("e")} OR (e.captured_at_source IN ('camera', 'sidecar') AND e.captured_at_precision IN ('datetime', 'date')))
        FROM json_each($ids) AS wanted
        LEFT JOIN effective_values AS e ON e.minnex_item_id = wanted.value
        LEFT JOIN item_capture_time_intent AS t ON t.minnex_item_id = wanted.value AND t.sort_order IS NULL AND t.kind IN ('datetime', 'date', 'rough');
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    var stampable = new List<(string Id, DateTime Minute)>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        var id = reader.GetString(0);
        if (!reader.IsDBNull(1))
        {
          var kind = reader.GetString(1);
          found[id] = new OwnTime(reader.IsDBNull(2) ? string.Empty : reader.GetString(2), kind == "rough" ? reader.IsDBNull(3) ? CapturePrecision.Year : reader.GetString(3) : kind, true);
          continue;
        }

        if (reader.IsDBNull(7) || reader.GetInt64(7) == 0)
        {
          continue;
        }

        var local = reader.GetString(4);
        found[id] = new OwnTime(local, reader.GetString(5), false);
        if (reader.GetInt64(6) == 1 && local.Length >= 16 && Minute(local[..16]) is { } minute)
        {
          stampable.Add((id, minute));
        }
      }
    }

    // A camera tag that a stamp holds is no time of the photo's own.
    if (stampable.Count > 0)
    {
      var stamps = Stamps(StampableMinutes(connection, transaction, stampable.Select(entry => entry.Minute).ToList()));
      foreach (var (id, minute) in stampable)
      {
        if (stamps.Any(stamp => stamp.Holds(minute)))
        {
          found.Remove(id);
        }
      }
    }

    return found;
  }

  /// <summary>An SQL condition on the minnex item <paramref name="minnexItemId"/> (a column): it has a place of its own that an area never replaces.</summary>
  public static string OwnPlace(string minnexItemId) => $"""
      (EXISTS (SELECT 1 FROM effective_values AS own_gps WHERE own_gps.minnex_item_id = {minnexItemId} AND own_gps.has_gps = 1 AND own_gps.location_source = 'gps' AND own_gps.location_stand_in = 0)
       OR EXISTS (SELECT 1 FROM item_place_intent AS own_spot WHERE own_spot.minnex_item_id = {minnexItemId} AND {Spot("own_spot")})
       OR EXISTS (SELECT 1 FROM item_inferred_places AS own_found WHERE own_found.minnex_item_id = {minnexItemId} AND own_found.context_only = 0 AND own_found.how IN ('route', 'visit', 'timeline', 'copy')))
      """;

  /// <summary>The minnex items among <paramref name="minnexItemIds"/> with a place of their own (<see cref="OwnPlace"/>).</summary>
  public static HashSet<string> OwnPlaces(SqliteConnection connection, SqliteTransaction? transaction, IReadOnlyCollection<string> minnexItemIds)
  {
    var found = new HashSet<string>(StringComparer.Ordinal);
    if (minnexItemIds.Count == 0)
    {
      return found;
    }

    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = $"SELECT wanted.value FROM json_each($ids) AS wanted WHERE {OwnPlace("wanted.value")};";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      found.Add(reader.GetString(0));
    }

    return found;
  }

  /// <summary>
  /// An SQL condition on a row of <c>item_place_intent</c> (<paramref name="place"/>, an alias): the place is a spot. An area
  /// (a rough place, with a radius) is never a position: no reader that wants a point takes it.
  /// </summary>
  public static string Spot(string place) => $"{place}.radius_m IS NULL";

  /// <summary>
  /// An SQL condition on a row of <c>item_capture_time_intent</c> (<paramref name="time"/>) of the minnex item
  /// <paramref name="minnexItemId"/>: the user's time applies. A date a rough sort gave yields to a time of the photo's own that
  /// fusion found to beat it (<see cref="BeatsBulkDate"/>); every other time the user gave applies.
  /// </summary>
  public static string TimeApplies(string time, string minnexItemId) =>
      $"({time}.sort_order IS NULL OR NOT EXISTS (SELECT 1 FROM effective_values AS own_time WHERE own_time.minnex_item_id = {minnexItemId} AND own_time.captured_at_source <> 'user'))";

  private static DateTime? Minute(string text) =>
      DateTime.TryParseExact(text, "yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var minute) ? minute : null;
}
