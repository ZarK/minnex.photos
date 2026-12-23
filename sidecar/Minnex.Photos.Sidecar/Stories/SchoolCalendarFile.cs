using System.Globalization;
using System.Text;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>One event of a calendar file: its first and last day and its summary.</summary>
public sealed record CalendarFileEvent(DateOnly First, DateOnly Last, string Summary, bool Recurring);

/// <summary>What an import read from a school calendar file.</summary>
/// <param name="Breaks">The school breaks, merged across the days of one break.</param>
/// <param name="Events">Every event the file has.</param>
/// <param name="Skipped">The summaries of events that are no break, with how many there were.</param>
public sealed record SchoolCalendarImport(string? Name, IReadOnlyList<OwnSchoolBreak> Breaks, int Events, IReadOnlyDictionary<string, int> Skipped);

/// <summary>
/// Reads a school calendar from an iCalendar (.ics) file: the VEVENT components' DTSTART, DTEND or
/// DURATION and SUMMARY, and the calendar's X-WR-CALNAME. Events whose summary names a school break
/// or a day off become breaks of the user's own calendar; an event naming a public holiday joins
/// the break it touches (Maundy Thursday to Easter Monday after the Easter break days); every other
/// event (an ordinary school day, a first school day, a parents' evening) is skipped and counted.
/// Recurring events are skipped too: a school calendar lists its dates.
/// </summary>
public static class SchoolCalendarFile
{
  /// <summary>The largest calendar file the import reads.</summary>
  public const int MaxLength = 4_000_000;

  // Words of the break kinds, in the languages of the countries whose school calendars people keep.
  private static readonly (SchoolBreakKind Kind, string[] Words)[] KindWords =
  [
    (SchoolBreakKind.Autumn, ["høstferie", "haustferie", "høstlov", "höstlov", "efterårsferie", "herbstferien", "herfstvakantie", "syysloma", "autumn break", "autumn holiday", "fall break", "vacances de la toussaint"]),
    (SchoolBreakKind.Christmas, ["juleferie", "juleferien", "jolaferie", "jullov", "joululoma", "weihnachtsferien", "kerstvakantie", "christmas break", "christmas holiday", "vacances de noël"]),
    (SchoolBreakKind.Winter, ["vinterferie", "vinterlov", "sportlov", "hiihtoloma", "talviloma", "winterferien", "krokusvakantie", "winter break", "winter holiday", "vacances d'hiver"]),
    (SchoolBreakKind.Easter, ["påskeferie", "påsklov", "pääsiäisloma", "osterferien", "paasvakantie", "easter break", "easter holiday", "vacances de pâques"]),
    (SchoolBreakKind.Summer, ["sommerferie", "sommarlov", "kesäloma", "sommerferien", "zomervakantie", "summer break", "summer holiday", "summer vacation", "grandes vacances", "vacances d'été"]),
  ];

  // Words of a day off school that is none of the named breaks: whole words, with their plural and
  // definite endings, and phrases.
  private static readonly string[] DayOffWords =
  [
    "fri", "fridag", "elevfri", "skolefri", "planleggingsdag", "planlegningsdag", "studiedag", "inneklemt",
    "ferie", "lov", "vakantie", "ferien", "schulfrei", "unterrichtsfrei", "brückentag", "vacances", "pont",
    "holiday", "break", "vacation",
  ];

  private static readonly string[] DayOffPhrases = ["fri dag", "fri for elev", "day off", "no school", "inset day", "pupil free", "teacher training"];

  private static readonly string[] Endings = ["", "s", "e", "en", "er", "ene", "et", "a", "ar", "ane"];

  // Summaries of school days, which are never a day off even when they name a break ("Siste skoledag før sommerferien").
  private static readonly string[] SchoolDayWords = ["skoledag", "skuledag", "school day", "schultag", "first day", "last day", "første dag", "siste dag"];

  // Public holidays: a day off anyway, which joins a break it touches but is no break of its own.
  private static readonly string[] HolidayWords =
  [
    "juledag", "nyttårsdag", "skjærtorsdag", "langfredag", "påskedag", "pinsedag", "himmelfart", "grunnlovsdag", "arbeidernes dag", "høytidsdag",
    "christmas day", "boxing day", "new year's day", "maundy thursday", "good friday", "easter monday", "easter sunday", "whit monday", "ascension",
  ];

  /// <summary>Reads the breaks of a school calendar file.</summary>
  public static SchoolCalendarImport Read(string text)
  {
    ArgumentNullException.ThrowIfNull(text);
    var (name, events) = Parse(text);
    var skipped = new SortedDictionary<string, int>(StringComparer.Ordinal);
    var dayOff = new List<(CalendarFileEvent Event, SchoolBreakKind Kind)>();
    var holidays = new HashSet<DateOnly>();
    foreach (var entry in events)
    {
      var holiday = false;
      var kind = entry.Recurring ? null : KindOf(entry.Summary, out holiday);
      if (kind is { } found)
      {
        dayOff.Add((entry, found));
      }
      else
      {
        if (holiday)
        {
          for (var day = entry.First; day <= entry.Last && day.DayNumber - entry.First.DayNumber < 7; day = day.AddDays(1))
          {
            holidays.Add(day);
          }
        }

        var key = entry.Summary.Length == 0 ? "(no summary)" : entry.Summary;
        skipped[key] = skipped.GetValueOrDefault(key) + 1;
      }
    }

    return new SchoolCalendarImport(name, Merge(dayOff, holidays), events.Count, skipped);
  }

  /// <summary>
  /// The kind of break a summary names; null for a public holiday (<paramref name="holiday"/> is then
  /// true) and for a summary that names no day off.
  /// </summary>
  public static SchoolBreakKind? KindOf(string summary, out bool holiday)
  {
    var text = summary.ToLowerInvariant();
    holiday = false;
    if (SchoolDayWords.Any(text.Contains))
    {
      return null;
    }

    foreach (var (kind, words) in KindWords)
    {
      if (words.Any(text.Contains))
      {
        return kind;
      }
    }

    // A day off named after a holiday ("Fri dag etter Kristi himmelfart", "Pont de l'Ascension") is a day off.
    var dayOff = DayOffPhrases.Any(text.Contains)
        || Words(text).Any(word => DayOffWords.Any(stem => word.StartsWith(stem, StringComparison.Ordinal) && Endings.Contains(word[stem.Length..])));
    if (dayOff)
    {
      return SchoolBreakKind.Other;
    }

    holiday = HolidayWords.Any(text.Contains);
    return null;
  }

  /// <summary>The calendar's name and its events, with folded lines joined and text values unescaped.</summary>
  public static (string? Name, IReadOnlyList<CalendarFileEvent> Events) Parse(string text)
  {
    ArgumentNullException.ThrowIfNull(text);
    string? name = null;
    var events = new List<CalendarFileEvent>();
    // The depth of nested components; an event's own properties are those at its depth, not an alarm's inside it.
    var depth = 0;
    var eventDepth = -1;
    string? summary = null;
    (DateOnly Day, bool DateOnly, bool Midnight)? start = null;
    (DateOnly Day, bool DateOnly, bool Midnight)? end = null;
    int? durationDays = null;
    var recurring = false;
    foreach (var line in Unfold(text))
    {
      var (property, parameters, value) = Split(line);
      if (property == "BEGIN")
      {
        depth++;
        if (value.Equals("VEVENT", StringComparison.OrdinalIgnoreCase) && eventDepth < 0)
        {
          eventDepth = depth;
          summary = null;
          start = end = null;
          durationDays = null;
          recurring = false;
        }

        continue;
      }

      if (property == "END")
      {
        if (value.Equals("VEVENT", StringComparison.OrdinalIgnoreCase) && depth == eventDepth)
        {
          eventDepth = -1;
          if (start is { } first)
          {
            events.Add(new CalendarFileEvent(first.Day, LastDay(first, end, durationDays), (summary ?? string.Empty).Trim(), recurring));
          }
        }

        depth--;
        continue;
      }

      if (eventDepth < 0)
      {
        if (property == "X-WR-CALNAME" && name is null && Unescape(value).Trim() is { Length: > 0 } calendarName)
        {
          name = calendarName;
        }

        continue;
      }

      if (depth != eventDepth)
      {
        continue;
      }

      switch (property)
      {
        case "SUMMARY":
          summary = Unescape(value);
          break;
        case "DTSTART":
          start = When(value, parameters);
          break;
        case "DTEND":
          end = When(value, parameters);
          break;
        case "DURATION":
          durationDays = Days(value);
          break;
        case "RRULE" or "RDATE":
          recurring = true;
          break;
      }
    }

    return (name, events);
  }

  private static IReadOnlyList<OwnSchoolBreak> Merge(List<(CalendarFileEvent Event, SchoolBreakKind Kind)> dayOff, HashSet<DateOnly> holidays)
  {
    var result = new List<OwnSchoolBreak>();
    foreach (var group in dayOff.GroupBy(entry => (entry.Kind, Name: entry.Kind == SchoolBreakKind.Other ? entry.Event.Summary : null)))
    {
      var days = new SortedSet<DateOnly>();
      foreach (var (entry, _) in group)
      {
        for (var day = entry.First; day <= entry.Last && days.Count <= 400; day = day.AddDays(1))
        {
          days.Add(day);
        }
      }

      var joins = group.Key.Kind != SchoolBreakKind.Other;
      var runs = new List<(DateOnly First, DateOnly Last)>();
      foreach (var day in days)
      {
        if (runs.Count > 0 && Joined(runs[^1].Last, day, joins ? holidays : null))
        {
          runs[^1] = (runs[^1].First, day);
        }
        else
        {
          runs.Add((day, day));
        }
      }

      foreach (var (first, last) in runs)
      {
        var from = first;
        var to = last;
        if (joins)
        {
          // A public holiday that touches the break is part of it, across a weekend too.
          while (Extends(to, forward: true, holidays) is { } next)
          {
            to = next;
          }

          while (Extends(from, forward: false, holidays) is { } previous)
          {
            from = previous;
          }
        }

        if (to.DayNumber - from.DayNumber < OwnSchoolCalendar.LongestBreakDays)
        {
          result.Add(new OwnSchoolBreak(group.Key.Kind, from, to, group.Key.Name));
        }
      }
    }

    return result.OrderBy(entry => entry.First).ThenBy(entry => entry.Kind).ToArray();
  }

  /// <summary>Whether a day continues a break that ended on <paramref name="last"/>: the next day, or across weekend days and public holidays only.</summary>
  private static bool Joined(DateOnly last, DateOnly day, HashSet<DateOnly>? holidays)
  {
    for (var between = last.AddDays(1); between < day; between = between.AddDays(1))
    {
      if (!IsWeekend(between) && holidays?.Contains(between) != true)
      {
        return false;
      }
    }

    return true;
  }

  /// <summary>The next (or previous) public holiday beyond <paramref name="day"/>, across weekend days, or null.</summary>
  private static DateOnly? Extends(DateOnly day, bool forward, HashSet<DateOnly> holidays)
  {
    var step = forward ? 1 : -1;
    for (var next = day.AddDays(step); Math.Abs(next.DayNumber - day.DayNumber) <= 3; next = next.AddDays(step))
    {
      if (holidays.Contains(next))
      {
        return next;
      }

      if (!IsWeekend(next))
      {
        return null;
      }
    }

    return null;
  }

  private static bool IsWeekend(DateOnly day) => day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;

  private static DateOnly LastDay((DateOnly Day, bool DateOnly, bool Midnight) start, (DateOnly Day, bool DateOnly, bool Midnight)? end, int? durationDays)
  {
    if (end is { } until)
    {
      // An end is exclusive: the day before for all-day events and for times at midnight.
      var last = until.DateOnly || until.Midnight ? until.Day.AddDays(-1) : until.Day;
      return last < start.Day ? start.Day : last;
    }

    return durationDays is > 0 ? start.Day.AddDays(durationDays.Value - 1) : start.Day;
  }

  private static (DateOnly Day, bool DateOnly, bool Midnight)? When(string value, string parameters)
  {
    var text = value.Trim();
    if (text.Length < 8 || !DateOnly.TryParseExact(text[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
    {
      return null;
    }

    var dateOnly = text.Length == 8 || parameters.Contains("VALUE=DATE", StringComparison.OrdinalIgnoreCase) && !parameters.Contains("VALUE=DATE-TIME", StringComparison.OrdinalIgnoreCase);
    var midnight = text.Length >= 15 && text.AsSpan(9, 6).SequenceEqual("000000");
    return (day, dateOnly, midnight);
  }

  /// <summary>Whole days of a DURATION such as P5D, P1W or P2DT12H (the hours of a partial day are left out).</summary>
  private static int? Days(string value)
  {
    var text = value.Trim().ToUpperInvariant();
    if (!text.StartsWith('P'))
    {
      return null;
    }

    var total = 0;
    var number = 0;
    foreach (var ch in text[1..])
    {
      if (char.IsAsciiDigit(ch))
      {
        number = (number * 10) + (ch - '0');
        continue;
      }

      if (ch == 'T')
      {
        break;
      }

      total += ch switch { 'W' => number * 7, 'D' => number, _ => 0 };
      number = 0;
    }

    return total > 0 ? total : null;
  }

  private static IEnumerable<string> Unfold(string text)
  {
    var current = new StringBuilder();
    foreach (var raw in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
    {
      if (raw.Length > 0 && (raw[0] == ' ' || raw[0] == '\t'))
      {
        current.Append(raw, 1, raw.Length - 1);
        continue;
      }

      if (current.Length > 0)
      {
        yield return current.ToString();
      }

      current.Clear().Append(raw.TrimEnd('\r'));
    }

    if (current.Length > 0)
    {
      yield return current.ToString();
    }
  }

  /// <summary>A content line's property name (upper case), its parameters and its value; a colon inside a quoted parameter does not end the name.</summary>
  private static (string Property, string Parameters, string Value) Split(string line)
  {
    var quoted = false;
    for (var index = 0; index < line.Length; index++)
    {
      var ch = line[index];
      if (ch == '"')
      {
        quoted = !quoted;
      }
      else if (ch == ':' && !quoted)
      {
        var head = line[..index];
        var semicolon = head.IndexOf(';');
        var property = (semicolon < 0 ? head : head[..semicolon]).Trim().ToUpperInvariant();
        return (property, semicolon < 0 ? string.Empty : head[(semicolon + 1)..], line[(index + 1)..]);
      }
    }

    return (string.Empty, string.Empty, string.Empty);
  }

  private static string Unescape(string value)
  {
    var builder = new StringBuilder(value.Length);
    for (var index = 0; index < value.Length; index++)
    {
      var ch = value[index];
      if (ch == '\\' && index + 1 < value.Length)
      {
        var next = value[++index];
        builder.Append(next is 'n' or 'N' ? '\n' : next);
      }
      else
      {
        builder.Append(ch);
      }
    }

    return builder.ToString();
  }

  private static IEnumerable<string> Words(string text) =>
      text.Split([' ', '\t', ',', ';', '.', '/', '-', '(', ')', ':', '!', '&'], StringSplitOptions.RemoveEmptyEntries);
}
