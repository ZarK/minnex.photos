using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// One visit from a visit timeline: where someone was, from when to when, under the name the app gave the
/// place. Times are UTC; <see cref="AccuracyMetres"/> comes from the number of decimals in the file.
/// </summary>
public sealed record Visit(
    string Id,
    string? Name,
    string? Kind,
    DateTime ArrivalUtc,
    DateTime DepartureUtc,
    int? OffsetMinutes,
    string? ZoneName,
    GeoPoint Position,
    int? AccuracyMetres,
    string SourceApp);

/// <summary>
/// One row of a workout summary CSV: a session without a route, times in UTC. <see cref="Id"/> is the row's own id,
/// <see cref="SportStructured"/> whether a file kind or an activity type (not free text) gave the sport.
/// </summary>
public sealed record WorkoutSummaryRow(
    int RowNumber,
    string Name,
    string Sport,
    string AppLabel,
    DateTime StartUtc,
    DateTime EndUtc,
    int DistanceMetres,
    int? AscentMetres,
    int? EnergyKcal,
    string? Id = null,
    bool SportStructured = false,
    NameKind NameKind = NameKind.Generated)
{
  /// <summary>The row as a workout source, with the offset of the zone the user was in (a summary has no position).</summary>
  public WorkoutSource ToSource(string fileKey, int offsetMinutes)
  {
    var numbers = new WorkoutNumbers(
        Sport,
        StartUtc,
        EndUtc,
        (int)Math.Round((EndUtc - StartUtc).TotalSeconds),
        DistanceMetres,
        AscentMetres,
        null,
        null,
        null,
        null,
        null,
        null,
        null,
        0,
        [],
        []);
    return new WorkoutSource($"{fileKey}#{RowNumber}", TrackFormat.SummaryCsv, Name, AppLabel, numbers, offsetMinutes, EnergyKcal)
    {
      Traits = new SourceTraits(fileKey, SourceOrigin.Summary)
      {
        ExternalIds = Id is null ? [] : ["gyroscope:" + Id],
        SportStructured = SportStructured,
        NameKind = NameKind,
        Stated = new StatedNumbers(DistanceMetres > 0 ? DistanceMetres : null, AscentMetres is > 0 ? AscentMetres : null),
      },
    };
  }
}

/// <summary>
/// Reads the CSV exports of workout summaries and visit timelines. Every CSV file is recognised by its name or
/// its first line; the reason a row cannot be read is never an error for the rest of the file.
/// </summary>
public static class TrackCsvReaders
{
  private const string SummaryApp = "Gyroscope";
  private static readonly Regex SummaryName = new(@"-(running|cycling|workouts)-export\.csv$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
  private static readonly Regex VisitsName = new(@"-visits-export\.csv$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
  private static readonly Regex ExplicitOffset = new(@"\d{2}:\d{2}(:\d{2}(\.\d+)?)?\s*(Z|[+-]\d{2}(:?\d{2})?)$", RegexOptions.CultureInvariant);

  /// <summary>What a CSV file holds: a summary file by its name, else a visit timeline by its name or first line.</summary>
  public static TrackFormat? Recognise(string fileName, string? firstLine)
  {
    ArgumentNullException.ThrowIfNull(fileName);
    if (SummaryName.IsMatch(fileName))
    {
      return TrackFormat.SummaryCsv;
    }

    if (VisitsName.IsMatch(fileName)
        || (firstLine is not null && (firstLine.Contains("arrivalTime", StringComparison.Ordinal) || firstLine.Contains("Arrival Time", StringComparison.Ordinal))))
    {
      return TrackFormat.VisitsCsv;
    }

    return null;
  }

  public static IReadOnlyList<WorkoutSummaryRow> ReadSummaries(TextReader text, string fileName)
  {
    ArgumentNullException.ThrowIfNull(text);
    var kind = SummaryName.Match(fileName) is { Success: true } match ? match.Groups[1].Value.ToLowerInvariant() : "workouts";
    var rows = new List<WorkoutSummaryRow>();
    var number = 0;
    foreach (var row in Rows(text))
    {
      number++;
      if (ParseExportTime(row.Get("start_time")) is not { } start || ParseExportTime(row.Get("end_time")) is not { } end)
      {
        continue;
      }

      var type = row.Get("type");
      var name = row.Get("name");
      var structured = kind is "running" or "cycling" ? kind : WorkoutSports.FromName(type);
      var sport = structured ?? WorkoutSummarizer.SportOf(type, name);
      var service = row.Get("service");
      var app = string.IsNullOrWhiteSpace(service)
          ? $"{SummaryApp} (export)"
          : string.Equals(service.Trim(), SummaryApp, StringComparison.OrdinalIgnoreCase) ? SummaryApp : $"{SummaryApp} ({service.Trim()})";
      rows.Add(new WorkoutSummaryRow(
          number,
          NonEmpty(name) ?? NonEmpty(type) ?? kind,
          sport,
          app,
          start,
          end,
          TrackXmlReaders.ParseDouble(row.Get("meters")) is { } metres ? (int)Math.Round(metres) : 0,
          TrackXmlReaders.ParseDouble(row.Get("climb")) is { } climb ? (int)Math.Round(climb) : null,
          TrackXmlReaders.ParseDouble(row.Get("calories")) is { } calories ? (int)Math.Round(calories) : null,
          NonEmpty(row.Get("id")),
          structured is not null,
          NonEmpty(name) is not null ? NameKind.Authored : NonEmpty(type) is not null ? NameKind.Generated : NameKind.FileName));
    }

    return rows;
  }

  /// <summary>
  /// Reads a visit timeline: the <c>Arrival Time</c> and <c>arrivalTime</c> column sets, and the
  /// <c>Start Time</c> export in UTC. A time without an offset is read in the file's time-zone name when it has
  /// one, else as UTC. A visit's offset is the one its time is written with, or its zone's; a time in UTC
  /// notation without a zone leaves it unknown. Rows without a readable time or position are skipped.
  /// </summary>
  public static IReadOnlyList<Visit> ReadVisits(TextReader text, string fileKey)
  {
    ArgumentNullException.ThrowIfNull(text);
    var visits = new List<Visit>();
    var number = 0;
    foreach (var row in Rows(text))
    {
      number++;
      string? name;
      string? kind;
      string? zone;
      string app;
      (DateTime Utc, int? Offset)? arrival;
      (DateTime Utc, int? Offset)? departure;
      if (row.Has("Arrival Time") || row.Has("arrivalTime"))
      {
        var titled = row.Has("Arrival Time");
        zone = NonEmpty(row.Get(titled ? "Time Zone" : "timeZone"));
        arrival = ParseVisitTime(row.Get(titled ? "Arrival Time" : "arrivalTime"), zone);
        departure = ParseVisitTime(row.Get(titled ? "Departure Time" : "departureTime"), zone);
        kind = NonEmpty(row.Get(titled ? "Activity" : "activity"));
        name = NonEmpty(row.Get(titled ? "Place" : "place")) ?? kind;
        app = "Rond";
      }
      else
      {
        zone = null;
        arrival = ParseExportTime(row.Get("Start Time")) is { } startUtc ? (startUtc, null) : null;
        departure = ParseExportTime(row.Get("End Time")) is { } endUtc ? (endUtc, null) : null;
        kind = null;
        name = NonEmpty(row.Get("Name"));
        var service = row.Get("Service");
        app = $"{SummaryApp} ({(string.IsNullOrWhiteSpace(service) ? "export" : service.Trim())})";
      }

      var latitudeText = (row.Get("latitude") ?? row.Get("Latitude"))?.Trim();
      var longitudeText = (row.Get("longitude") ?? row.Get("Longitude"))?.Trim();
      if (arrival is not { } from || departure is not { } to
          || TrackXmlReaders.ParseDouble(latitudeText) is not { } latitude
          || TrackXmlReaders.ParseDouble(longitudeText) is not { } longitude)
      {
        continue;
      }

      visits.Add(new Visit(
          $"{fileKey}#{number}",
          name,
          kind,
          from.Utc,
          to.Utc,
          from.Offset,
          zone,
          new GeoPoint(Math.Round(latitude, 5), Math.Round(longitude, 5)),
          AccuracyFromDecimals(latitudeText!, longitudeText!, latitude),
          app));
    }

    return visits;
  }

  /// <summary>
  /// How precise a position is from the decimals the file gives: half a unit of the last decimal, in metres, of
  /// the latitude (× 110,540) or of the longitude (× 111,320 × cos latitude), whichever is larger.
  /// </summary>
  public static int AccuracyFromDecimals(string latitudeText, string longitudeText, double latitude)
  {
    static int Decimals(string value)
    {
      var dot = value.IndexOf('.', StringComparison.Ordinal);
      return dot < 0 ? 0 : value.Length - dot - 1;
    }

    var latitudeMetres = 0.5 * Math.Pow(10, -Decimals(latitudeText)) * GeoMath.MetresPerDegreeLatitude;
    var longitudeMetres = 0.5 * Math.Pow(10, -Decimals(longitudeText)) * GeoMath.MetresPerDegreeLongitude * Math.Cos(latitude * Math.PI / 180);
    return (int)Math.Round(Math.Max(latitudeMetres, longitudeMetres));
  }

  /// <summary>An export time <c>YYYY-MM-DD-HH:MM:SS</c> in UTC.</summary>
  public static DateTime? ParseExportTime(string? text) =>
      DateTime.TryParseExact(text?.Trim(), "yyyy-MM-dd-HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
          ? parsed
          : null;

  private static (DateTime Utc, int? Offset)? ParseVisitTime(string? text, string? zone)
  {
    if (string.IsNullOrWhiteSpace(text))
    {
      return null;
    }

    var trimmed = text.Trim();
    if (ExplicitOffset.IsMatch(trimmed))
    {
      // A time in UTC notation (Z) says nothing of the local clock: the offset is the zone's, when the file names one.
      return DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out var withOffset)
          ? (withOffset.UtcDateTime, trimmed.EndsWith('Z') || trimmed.EndsWith('z') ? StoryTimeZones.OffsetMinutes(zone, withOffset.UtcDateTime) : (int)Math.Round(withOffset.Offset.TotalMinutes))
          : null;
    }

    if (!DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
    {
      return null;
    }

    if (StoryTimeZones.ToUtc(zone, local) is { } utc)
    {
      return (utc, StoryTimeZones.OffsetMinutes(zone, utc));
    }

    return (DateTime.SpecifyKind(local, DateTimeKind.Utc), null);
  }

  private static string? NonEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

  internal static IEnumerable<CsvRow> Rows(TextReader text)
  {
    string[]? header = null;
    foreach (var fields in Records(text))
    {
      if (header is null)
      {
        header = fields.Select(field => field.Trim().TrimStart('\uFEFF')).ToArray();
        continue;
      }

      if (fields.Count == 1 && fields[0].Length == 0)
      {
        continue;
      }

      yield return new CsvRow(header, fields);
    }
  }

  /// <summary>RFC 4180 records: quoted fields may hold commas, doubled quotes and line breaks.</summary>
  internal static IEnumerable<List<string>> Records(TextReader text)
  {
    var fields = new List<string>();
    var field = new StringBuilder();
    var quoted = false;
    var any = false;
    int next;
    while ((next = text.Read()) >= 0)
    {
      var character = (char)next;
      any = true;
      if (quoted)
      {
        if (character == '"')
        {
          if (text.Peek() == '"')
          {
            field.Append('"');
            text.Read();
          }
          else
          {
            quoted = false;
          }
        }
        else
        {
          field.Append(character);
        }

        continue;
      }

      switch (character)
      {
        case '"':
          quoted = true;
          break;
        case ',':
          fields.Add(field.ToString());
          field.Clear();
          break;
        case '\r':
          break;
        case '\n':
          fields.Add(field.ToString());
          field.Clear();
          yield return fields;
          fields = [];
          any = false;
          break;
        default:
          field.Append(character);
          break;
      }
    }

    if (any)
    {
      fields.Add(field.ToString());
      yield return fields;
    }
  }

  internal sealed class CsvRow(string[] header, List<string> fields)
  {
    public bool Has(string column) => Array.IndexOf(header, column) >= 0;

    public string? Get(string column)
    {
      var index = Array.IndexOf(header, column);
      return index >= 0 && index < fields.Count ? fields[index] : null;
    }
  }
}
