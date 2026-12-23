using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar.Stories;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The user's own school calendar and school region (library settings <c>days.schoolCalendar</c> and
/// <c>days.schoolRegion</c>): importing a school calendar file (.ics) and entering the breaks of a
/// school year by hand. Each is one logged change of the setting, undone like any other.
/// </summary>
internal static class IntentSchoolCalendar
{
  /// <summary>The most breaks one school year can hold: the breaks and every separate day off.</summary>
  public const int MaxBreaksPerYear = 60;

  /// <summary>The most breaks the whole calendar can hold.</summary>
  public const int MaxBreaks = 2_000;

  /// <summary>
  /// <c>schoolCalendar.import</c> {ics, name?}: reads the breaks of an iCalendar file and puts them
  /// in the user's own calendar, in place of the breaks it had in the school years the file covers.
  /// The result names what was read and what was left out.
  /// </summary>
  public static void Import(IntentCommandContext c)
  {
    c.Payload.AllowOnly("ics", "name");
    c.RequireTargetCount(0, string.Empty);
    var text = c.Payload.RequiredString("ics", SchoolCalendarFile.MaxLength, trim: false);
    var name = c.Payload.OptionalString("name", 200);
    var imported = SchoolCalendarFile.Read(text);
    if (imported.Events == 0)
    {
      throw new IntentValidationException(c.Payload.Field("ics"), "The file has no calendar events.");
    }

    if (imported.Breaks.Count == 0)
    {
      throw new IntentValidationException(c.Payload.Field("ics"), $"None of the {imported.Events.ToString(CultureInfo.InvariantCulture)} events names a school break or a day off.");
    }

    var byYear = imported.Breaks.GroupBy(entry => entry.SchoolYear).ToArray();
    if (byYear.Any(year => year.Count() > MaxBreaksPerYear))
    {
      throw new IntentValidationException(c.Payload.Field("ics"), $"A school year can hold at most {MaxBreaksPerYear.ToString(CultureInfo.InvariantCulture)} breaks.");
    }

    var current = OwnSchoolCalendar.FromJson(c.Write.ReadNode(Key));
    var calendar = current.Replace(byYear.Select(year => year.Key).ToHashSet(StringComparer.Ordinal), imported.Breaks, name ?? imported.Name);
    Store(c, calendar, c.Payload.Field("ics"));
    c.Action = "school_calendar.import";
    c.Label = $"Own school calendar: {Describe(imported.Breaks.Count)} from {calendar.Name ?? "a calendar file"}";
    c.Write.AddCreated("schoolCalendar", new JsonObject
    {
      ["events"] = imported.Events,
      ["breaks"] = imported.Breaks.Count,
      ["schoolYears"] = new JsonArray(byYear.Select(year => (JsonNode?)year.Key).Order().ToArray()),
      ["skipped"] = new JsonObject(imported.Skipped.OrderByDescending(pair => pair.Value).Take(20).Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)pair.Value))),
    });
  }

  /// <summary>
  /// <c>schoolCalendar.setBreaks</c> {schoolYear, breaks: [{kind, first, last, name?}]}: the breaks
  /// of one school year by hand, in place of the ones the user's calendar had for it. An empty list
  /// takes the school year out of the user's calendar.
  /// </summary>
  public static void SetBreaks(IntentCommandContext c)
  {
    c.Payload.AllowOnly("schoolYear", "breaks");
    c.RequireTargetCount(0, string.Empty);
    var schoolYear = c.Payload.RequiredString("schoolYear");
    if (SchoolBreakKinds.StartYear(schoolYear) is not { } start || start < 1826 || start > 2200)
    {
      throw new IntentValidationException(c.Payload.Field("schoolYear"), "schoolYear must name a school year such as 2026-27.");
    }

    var entries = c.Payload.OptionalObjects("breaks", MaxBreaksPerYear) ?? throw new IntentValidationException(c.Payload.Field("breaks"), "breaks is required.");
    var breaks = new List<OwnSchoolBreak>();
    foreach (var entry in entries)
    {
      entry.AllowOnly("kind", "first", "last", "name");
      var read = Break(entry);
      if (read.SchoolYear != schoolYear)
      {
        throw new IntentValidationException(entry.Field("first"), $"The break {read.First:yyyy-MM-dd} to {read.Last:yyyy-MM-dd} belongs to the school year {read.SchoolYear}, not {schoolYear}.");
      }

      breaks.Add(read);
    }

    var current = OwnSchoolCalendar.FromJson(c.Write.ReadNode(Key));
    var calendar = current.Replace(new HashSet<string>(StringComparer.Ordinal) { schoolYear }, breaks, null);
    Store(c, calendar, c.Payload.Field("breaks"));
    c.Action = "school_calendar.set_breaks";
    c.Label = breaks.Count == 0 ? $"Own school calendar {schoolYear}: taken out" : $"Own school calendar {schoolYear}: {Describe(breaks.Count)}";
  }

  /// <summary>"no breaks", "1 break", "12 breaks".</summary>
  public static string Describe(int breaks) => breaks switch
  {
    0 => "no breaks",
    1 => "1 break",
    _ => $"{breaks.ToString(CultureInfo.InvariantCulture)} breaks",
  };

  /// <summary>The value check of <c>days.schoolRegion</c>: a region of the shipped school calendars, or null for the region of the user's home.</summary>
  public static JsonNode? RegionValue(JsonElement value, string field)
  {
    if (value.ValueKind == JsonValueKind.Null)
    {
      return null;
    }

    return value.ValueKind == JsonValueKind.String && value.GetString()!.Trim() is { Length: >= 2 } code && SchoolHolidayPack.Shipped.IsRegionCode(code)
        ? JsonValue.Create(code)
        : throw new IntentValidationException(field, "value must be a school region such as NO-46 or NO-4601, or null for the region of your home.");
  }

  /// <summary>The value check of <c>days.schoolCalendar</c>: {name?, breaks: [{kind, first, last, name?}]}, or null for none.</summary>
  public static JsonNode? CalendarValue(JsonElement value, string field)
  {
    if (value.ValueKind == JsonValueKind.Null)
    {
      return null;
    }

    if (value.ValueKind != JsonValueKind.Object)
    {
      throw new IntentValidationException(field, "value must be a school calendar {name, breaks} or null.");
    }

    var payload = new IntentPayload(value, field);
    payload.AllowOnly("name", "breaks");
    var breaks = (payload.OptionalObjects("breaks", MaxBreaks) ?? throw new IntentValidationException(payload.Field("breaks"), "breaks is required."))
        .Select(entry =>
        {
          entry.AllowOnly("kind", "first", "last", "name");
          return Break(entry);
        })
        .ToArray();
    return new OwnSchoolCalendar(payload.OptionalString("name", 200), breaks).ToJson();
  }

  private static IntentKey Key => IntentKey.Of(IntentTargetKind.LibrarySetting, IntentSettings.SchoolCalendar, "value");

  private static void Store(IntentCommandContext c, OwnSchoolCalendar calendar, string field)
  {
    if (calendar.Breaks.Count > MaxBreaks)
    {
      throw new IntentValidationException(field, $"The school calendar can hold at most {MaxBreaks.ToString(CultureInfo.InvariantCulture)} breaks.");
    }

    c.Write.Set(Key, calendar.Breaks.Count == 0 ? null : calendar.ToJson());
    c.Write.Queue(IntentWriteKind.CalendarSetting);
  }

  private static OwnSchoolBreak Break(IntentPayload entry)
  {
    var kind = SchoolBreakKinds.Parse(entry.RequiredChoice("kind", SchoolBreakKinds.Ids.ToArray()))!.Value;
    var first = Day(entry, "first");
    var last = Day(entry, "last");
    if (last < first)
    {
      throw new IntentValidationException(entry.Field("last"), "last must be on or after first.");
    }

    if (last.DayNumber - first.DayNumber >= OwnSchoolCalendar.LongestBreakDays)
    {
      throw new IntentValidationException(entry.Field("last"), $"A break can be at most {OwnSchoolCalendar.LongestBreakDays.ToString(CultureInfo.InvariantCulture)} days long.");
    }

    return new OwnSchoolBreak(kind, first, last, entry.OptionalString("name", 100) is { Length: > 0 } name ? name : null);
  }

  private static DateOnly Day(IntentPayload entry, string name) =>
      DateOnly.TryParseExact(entry.RequiredString(name), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
          ? day
          : throw new IntentValidationException(entry.Field(name), $"{name} must be a date such as 2026-10-05.");
}
