// What says when a photo without a time of day was taken (10-tidy-mode 3.12): the photos it looks like,
// a date and time in the name it had, its number among the camera's files, the photos taken at the same
// place, and the photos with the same people. Every piece of evidence names the photos it comes from, so
// a suggestion can show why.

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>One piece of evidence for when a photo was taken.</summary>
/// <param name="Day">The day it points at, <c>YYYY-MM-DD</c>.</param>
/// <param name="Minute">The minute of that day; null when the evidence gives the day alone.</param>
/// <param name="Kind"><c>like</c>, <c>name</c>, <c>number</c>, <c>place</c> or <c>people</c>.</param>
/// <param name="Evidence">The minnex items the evidence comes from; empty for a name.</param>
internal sealed record TidyTimeVote(string Day, double? Minute, string Kind, double Weight, IReadOnlyList<string> Evidence, string? Text = null);

internal static class TidyTimeEvidence
{
  /// <summary>Photos this close count as taken at the same place.</summary>
  public const double SamePlaceKilometres = 0.25;

  /// <summary>How many days either side of a photo's day the same place is looked for.</summary>
  public const int PlaceDaysAround = 14;

  /// <summary>File numbers further apart than this say nothing about each other.</summary>
  public const long NumberReach = 200;

  private const int EvidenceShown = 8;

  private static readonly Regex NameDateTime = new(
      @"(?<![0-9])(?<y>(?:19|20)\d\d)[-_.]?(?<m>0[1-9]|1[0-2])[-_.]?(?<d>0[1-9]|[12]\d|3[01])[ _T-]+(?<h>[01]\d|2[0-3])[.\-:_]?(?<mi>[0-5]\d)[.\-:_]?(?<s>[0-5]\d)(?![0-9])",
      RegexOptions.CultureInvariant);

  private static readonly Regex NameDate = new(
      @"(?<![0-9])(?<y>(?:19|20)\d\d)[-_.](?<m>0[1-9]|1[0-2])[-_.](?<d>0[1-9]|[12]\d|3[01])(?![0-9])",
      RegexOptions.CultureInvariant);

  private static readonly Regex NameMonthDate = new(
      @"(?<![A-Za-z])(?<mon>Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)[a-z]*[ _-](?<d>\d{1,2})[ _,-]+(?<y>(?:19|20)\d\d)(?![0-9])",
      RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

  private static readonly string[] Months = { "jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec" };

  /// <summary>
  /// The date, and the time of day when there is one, written in a photo's own name. Midnight and the
  /// day-only stand-in of 16:00:00 count as no time of day.
  /// </summary>
  public static (string Day, double? Minute, string Text)? InName(string ownName)
  {
    if (NameDateTime.Match(ownName) is { Success: true } full && Valid(full, out var day))
    {
      var hour = int.Parse(full.Groups["h"].ValueSpan, CultureInfo.InvariantCulture);
      var minute = int.Parse(full.Groups["mi"].ValueSpan, CultureInfo.InvariantCulture);
      var second = int.Parse(full.Groups["s"].ValueSpan, CultureInfo.InvariantCulture);
      var standIn = (hour == 0 || hour == 16) && minute == 0 && second == 0;
      return (day, standIn ? null : (hour * 60) + minute + (second / 60.0), full.Value);
    }

    if (NameDate.Match(ownName) is { Success: true } date && Valid(date, out day))
    {
      return (day, null, date.Value);
    }

    if (NameMonthDate.Match(ownName) is { Success: true } named)
    {
      var month = Array.IndexOf(Months, named.Groups["mon"].Value[..3].ToLowerInvariant()) + 1;
      var year = int.Parse(named.Groups["y"].ValueSpan, CultureInfo.InvariantCulture);
      var dayOfMonth = int.Parse(named.Groups["d"].ValueSpan, CultureInfo.InvariantCulture);
      if (month > 0 && dayOfMonth >= 1 && dayOfMonth <= DateTime.DaysInMonth(year, month))
      {
        return (string.Create(CultureInfo.InvariantCulture, $"{year:0000}-{month:00}-{dayOfMonth:00}"), null, named.Value);
      }
    }

    return null;
  }

  private static bool Valid(Match match, out string day)
  {
    var year = int.Parse(match.Groups["y"].ValueSpan, CultureInfo.InvariantCulture);
    var month = int.Parse(match.Groups["m"].ValueSpan, CultureInfo.InvariantCulture);
    var dayOfMonth = int.Parse(match.Groups["d"].ValueSpan, CultureInfo.InvariantCulture);
    day = string.Create(CultureInfo.InvariantCulture, $"{year:0000}-{month:00}-{dayOfMonth:00}");
    return dayOfMonth <= DateTime.DaysInMonth(year, month);
  }

  private static readonly Regex CameraNumber = new(@"(?<stem>[A-Za-z]{1,8}_?)(?<n>\d{3,8})(?![0-9])", RegexOptions.CultureInvariant);

  /// <summary>How many days either side of a photo's day the camera's numbered files are looked for.</summary>
  public const int NumberDaysAround = 60;

  /// <summary>
  /// The number a camera gave a photo, with the letters before it: <c>IMG_0618</c> is <c>IMG_</c> and
  /// 618, <c>158-_DSC0054</c> is <c>DSC</c> and 54. Null when the name holds no such number.
  /// </summary>
  public static (string Stem, long Number)? Numbered(string ownName)
  {
    // The part of the name that is a date is not a camera's number.
    var name = NameDateTime.Replace(ownName, " ");
    name = NameDate.Replace(name, " ");
    var matches = CameraNumber.Matches(name);
    if (matches.Count == 0)
    {
      return null;
    }

    var last = matches[^1];
    return long.TryParse(last.Groups["n"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
        ? (last.Groups["stem"].Value.ToUpperInvariant(), number)
        : null;
  }

  /// <summary>The days a photo's numbered neighbours are looked for on: from the first, <c>YYYY-MM-DD</c>, to before the second.</summary>
  public static (string From, string To) NumberWindow(string day)
  {
    var date = DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    return (date.AddDays(-NumberDaysAround).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), date.AddDays(NumberDaysAround + 1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
  }

  /// <summary>The days from <paramref name="from"/> to before <paramref name="to"/>, <c>YYYY-MM-DD</c>.</summary>
  public static IReadOnlyList<string> DaysOf(string from, string to)
  {
    var first = DateOnly.ParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    var end = DateOnly.ParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    return Enumerable.Range(0, Math.Max(0, end.DayNumber - first.DayNumber)).Select(offset => first.AddDays(offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToArray();
  }

  /// <summary>
  /// The minnex items taken on a day or the days around it whose own names have <paramref name="stem"/> before their
  /// number, with that number: the camera's numbered photos that <see cref="NumberedNear"/> chooses from, for every
  /// photo of the day whose number has those letters before it. Taken on those days is as the camera recorded it,
  /// as the user set the time, or as a look-alike lent it (<paramref name="lent"/>, the items whose lent time falls
  /// on those days). Only the names are read here; the photos themselves are read for the numbers near a photo's.
  /// </summary>
  public static IReadOnlyList<(string MinnexItemId, long Number)> NumberedIds(SqliteConnection connection, string stem, string day, IReadOnlyCollection<string> lent)
  {
    var (from, to) = NumberWindow(day);
    var numbered = new List<(string, long)>();
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT m.id, m.file_name FROM minnex_items AS m
        WHERE m.state = 'active' AND m.captured_at >= $from AND m.captured_at < $to AND m.file_name LIKE $like ESCAPE '\'
        UNION ALL
        SELECT m.id, m.file_name FROM item_capture_time_intent AS t JOIN minnex_items AS m ON m.id = t.minnex_item_id
        WHERE m.state = 'active' AND t.local_datetime >= $from AND t.local_datetime < $to AND m.file_name LIKE $like ESCAPE '\'
        UNION ALL
        SELECT m.id, m.file_name FROM json_each($lent) AS l JOIN minnex_items AS m ON m.id = l.value
        WHERE m.state = 'active' AND m.file_name LIKE $like ESCAPE '\';
        """;
    command.Parameters.AddWithValue("$from", from);
    command.Parameters.AddWithValue("$to", to);
    command.Parameters.AddWithValue("$like", "%" + stem.Replace(@"\", @"\\", StringComparison.Ordinal).Replace("%", @"\%", StringComparison.Ordinal).Replace("_", @"\_", StringComparison.Ordinal) + "%");
    command.Parameters.AddWithValue("$lent", JsonSerializer.Serialize(lent));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      if (Numbered(FileNameWords.OwnNameOf(reader.IsDBNull(1) ? null : reader.GetString(1))) is { } own && own.Stem == stem)
      {
        numbered.Add((reader.GetString(0), own.Number));
      }
    }

    return numbered;
  }

  /// <summary>
  /// The photos with a time that the same camera numbered close to a photo, among the candidates of its day
  /// and the days around it: what <see cref="ByNumber"/> reads.
  /// </summary>
  public static IReadOnlyList<TidyItem> NumberedNear(TidyItem item, IEnumerable<TidyItem> candidates)
  {
    if (Numbered(item.FileName) is not { } own)
    {
      return Array.Empty<TidyItem>();
    }

    return candidates
        .Where(other => other.MinnexItemId != item.MinnexItemId && other.TimeKind == TidyTimeKind.Real && other.Minutes is not null && other.Day is not null && !other.Veiled
            && other.CameraModel == item.CameraModel && Numbered(other.FileName) is { } theirs && theirs.Stem == own.Stem && Math.Abs(theirs.Number - own.Number) <= NumberReach)
        .ToArray();
  }

  /// <summary>
  /// The time a photo's number says: between the camera's numbered photos either side of it when
  /// both were taken the same day, else beside the closer one when that is at most 20 numbers away.
  /// </summary>
  public static TidyTimeVote? ByNumber(TidyItem item, IReadOnlyList<TidyItem> candidates)
  {
    if (Numbered(item.FileName) is not { } own)
    {
      return null;
    }

    (TidyItem Item, long Number)? before = null;
    (TidyItem Item, long Number)? after = null;
    foreach (var other in candidates)
    {
      var number = Numbered(other.FileName)!.Value.Number;
      if (number < own.Number && (before is null || number > before.Value.Number))
      {
        before = (other, number);
      }
      else if (number > own.Number && (after is null || number < after.Value.Number))
      {
        after = (other, number);
      }
    }

    if (before is { } b && after is { } a && b.Item.Day == a.Item.Day && a.Item.Minutes >= b.Item.Minutes)
    {
      var share = (own.Number - b.Number) / (double)(a.Number - b.Number);
      return new TidyTimeVote(b.Item.Day!, b.Item.Minutes!.Value + (share * (a.Item.Minutes!.Value - b.Item.Minutes.Value)), "number", 0.9, new[] { b.Item.MinnexItemId, a.Item.MinnexItemId });
    }

    // One neighbour, or neighbours on different days: the closer one, when its number is close.
    var closer = before is null ? after : after is null ? before : own.Number - before.Value.Number <= after.Value.Number - own.Number ? before : after;
    if (closer is not { } one)
    {
      return null;
    }

    var gap = Math.Abs(one.Number - own.Number);
    return gap > 20 ? null : new TidyTimeVote(one.Item.Day!, one.Item.Minutes!.Value, "number", 0.6 - (gap * 0.01), new[] { one.Item.MinnexItemId });
  }

  /// <summary>
  /// The stretch of a day when most of the given photos were taken: photos less than an hour apart are
  /// one stretch, the longest stretch wins, and its middle photo gives the minute.
  /// </summary>
  public static (double Minute, IReadOnlyList<TidyItem> Photos)? BusiestStretch(IEnumerable<TidyItem> photos)
  {
    var ordered = photos.Where(photo => photo.Minutes is not null).OrderBy(photo => photo.Minutes).ToArray();
    if (ordered.Length == 0)
    {
      return null;
    }

    var best = (Start: 0, Length: 0);
    var start = 0;
    for (var position = 1; position <= ordered.Length; position++)
    {
      if (position == ordered.Length || ordered[position].Minutes!.Value - ordered[position - 1].Minutes!.Value > 60)
      {
        if (position - start > best.Length)
        {
          best = (start, position - start);
        }

        start = position;
      }
    }

    var stretch = ordered.Skip(best.Start).Take(best.Length).ToArray();
    return (stretch[stretch.Length / 2].Minutes!.Value, stretch);
  }

  /// <summary>The photos of a list taken at the same place as a photo.</summary>
  public static IEnumerable<TidyItem> AtSamePlace(TidyItem item, IEnumerable<TidyItem> others) =>
      item.HasSpot
          ? others.Where(other => other.HasSpot && other.MinnexItemId != item.MinnexItemId
              && TidyGeo.Kilometres(item.SpotLatitude!.Value, item.SpotLongitude!.Value, other.SpotLatitude!.Value, other.SpotLongitude!.Value) <= SamePlaceKilometres)
          : Enumerable.Empty<TidyItem>();

  /// <summary>A vote from photos that share something with a photo (its place, its people) on one day.</summary>
  public static TidyTimeVote? FromShared(string kind, string day, IEnumerable<TidyItem> shared, double weight)
  {
    if (BusiestStretch(shared) is not { } stretch)
    {
      return null;
    }

    return new TidyTimeVote(day, stretch.Minute, kind, weight * TidyGeo.Confidence(stretch.Photos.Count), Spread(stretch.Photos));
  }

  /// <summary>Up to eight of a list, spread evenly over it, as ids.</summary>
  public static IReadOnlyList<string> Spread(IReadOnlyList<TidyItem> photos)
  {
    if (photos.Count <= EvidenceShown)
    {
      return photos.Select(photo => photo.MinnexItemId).ToArray();
    }

    return Enumerable.Range(0, EvidenceShown).Select(index => photos[index * photos.Count / EvidenceShown].MinnexItemId).ToArray();
  }

  /// <summary>
  /// Who is in each photo: the person a face is named as, else the group of faces that look like one
  /// person. A photo without such faces has no entry.
  /// </summary>
  public static IReadOnlyDictionary<string, HashSet<string>> Who(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds)
  {
    var who = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
    if (minnexItemIds.Count == 0 || !HasFaces(connection))
    {
      return who;
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT f.minnex_item_id, COALESCE(p.owner_person_id, p.group_face_id)
        FROM faces AS f JOIN face_people AS p ON p.face_id = f.id
        WHERE f.minnex_item_id IN (SELECT value FROM json_each($ids)) AND f.kind = 'person' AND COALESCE(p.owner_person_id, p.group_face_id) IS NOT NULL;
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var id = reader.GetString(0);
      if (!who.TryGetValue(id, out var set))
      {
        who[id] = set = new HashSet<string>(StringComparer.Ordinal);
      }

      set.Add(reader.GetString(1));
    }

    return who;
  }

  private static bool HasFaces(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('faces', 'face_people');";
    return command.ExecuteScalar() is long tables && tables == 2;
  }

  /// <summary>
  /// The time most of the evidence agrees on: the votes within 20 minutes of the strongest stretch,
  /// at the minute of the strongest single vote among them. Null without a vote that gives a minute.
  /// </summary>
  public static (double Minute, double Weight, IReadOnlyList<TidyTimeVote> Votes)? Agreed(IReadOnlyList<TidyTimeVote> votes)
  {
    var timed = votes.Where(vote => vote.Minute is not null).ToArray();
    (double Weight, TidyTimeVote[] Votes)? best = null;
    foreach (var centre in timed)
    {
      var near = timed.Where(vote => Math.Abs(vote.Minute!.Value - centre.Minute!.Value) <= 20).ToArray();
      var weight = near.Sum(vote => vote.Weight);
      if (best is null || weight > best.Value.Weight)
      {
        best = (weight, near);
      }
    }

    if (best is not { } found)
    {
      return null;
    }

    var strongest = found.Votes.OrderByDescending(vote => vote.Weight).First();
    return (strongest.Minute!.Value, found.Weight, found.Votes);
  }
}
