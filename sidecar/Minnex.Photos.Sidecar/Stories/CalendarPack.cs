using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>A subdivision of a country in the calendar pack: its code (as the holiday data names it) and its name.</summary>
public sealed record CalendarSubdivision(string Code, string Name);

/// <summary>
/// A flag day or tradition of a country's own table: a fixed date, the n-th weekday of a month (n = -1 is the last)
/// or a number of days from the Gregorian Easter, from its first year to its last. <see cref="Every"/> above 1 keeps
/// only the years whose remainder by it is <see cref="Remainder"/> (an election every fourth year).
/// </summary>
public sealed record CalendarRule(
    string Name,
    CalendarDayKind Kind,
    int FromYear,
    int? ToYear = null,
    int Month = 0,
    int Day = 0,
    DayOfWeek? Weekday = null,
    int Nth = 0,
    int? EasterOffset = null,
    int Every = 1,
    int Remainder = 0)
{
  /// <summary>The rule's date in a year, or null when the rule does not apply that year.</summary>
  public DateOnly? DateIn(int year)
  {
    if (year < FromYear || (ToYear is { } last && year > last) || (Every > 1 && year % Every != Remainder))
    {
      return null;
    }

    if (EasterOffset is { } offset)
    {
      return ReligiousCalendar.GregorianEaster(year).AddDays(offset);
    }

    if (Weekday is not { } weekday)
    {
      return new DateOnly(year, Month, Day);
    }

    if (Nth > 0)
    {
      var first = new DateOnly(year, Month, 1);
      return first.AddDays((((int)weekday - (int)first.DayOfWeek + 7) % 7) + (7 * (Nth - 1)));
    }

    var lastDay = new DateOnly(year, Month, DateTime.DaysInMonth(year, Month));
    return lastDay.AddDays(-(((int)lastDay.DayOfWeek - (int)weekday + 7) % 7));
  }
}

/// <summary>
/// The calendar pack shipped with the sidecar (calendar-pack.zip, built by scripts/calendar/build-calendar-pack.py):
/// public holidays and observances of every country and subdivision for the pack's years, the Hindu and Buddhist
/// days, the flag-day and tradition tables of some countries, and the table from admin-1 regions to subdivisions.
/// The header is read when the pack opens; a country's days are read the first time a date of that country is
/// asked for, so only the countries in use are ever loaded.
/// </summary>
public sealed class CalendarPack : ICalendarDaySource
{
  public const string ResourceName = "calendar-pack.zip";

  /// <summary>The kind of a subdivision row that says the national day of that date and name does not apply there.</summary>
  private const string NotHere = "-";

  private static readonly Lazy<CalendarPack> ShippedPack = new(() =>
  {
    using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
        ?? throw new InvalidOperationException($"The sidecar has no embedded {ResourceName}.");
    using var copy = new MemoryStream();
    stream.CopyTo(copy);
    return new CalendarPack(copy.ToArray());
  });

  private readonly byte[] archive;
  private readonly object archiveLock = new();
  private readonly Dictionary<string, CountryEntry> countries = new(StringComparer.Ordinal);
  private readonly Dictionary<string, (string Country, string Subdivision)> admin1 = new(StringComparer.Ordinal);
  private readonly ConcurrentDictionary<string, Lazy<CountryDays>> loaded = new(StringComparer.Ordinal);
  private readonly Dictionary<DateOnly, List<CalendarDay>> religious = new();

  public CalendarPack(byte[] archive)
  {
    ArgumentNullException.ThrowIfNull(archive);
    this.archive = archive;
    using var zip = new ZipArchive(new MemoryStream(archive, writable: false), ZipArchiveMode.Read);
    using (var header = JsonDocument.Parse(Read(zip, "pack.json")))
    {
      var root = header.RootElement;
      Format = root.GetProperty("format").GetInt32();
      var source = root.GetProperty("source");
      SourceName = source.GetProperty("name").GetString()!;
      SourceVersion = source.GetProperty("version").GetString()!;
      SourceLicence = source.GetProperty("licence").GetString()!;
      SourceUrl = source.GetProperty("url").GetString()!;
      FirstYear = root.GetProperty("years")[0].GetInt32();
      LastYear = root.GetProperty("years")[1].GetInt32();
      var generator = root.GetProperty("generator");
      GeneratorSha256 = generator.GetProperty("script").GetString()!;
      RequirementsSha256 = generator.GetProperty("requirements").GetString()!;
      var rules = root.GetProperty("rules");
      foreach (var country in root.GetProperty("countries").EnumerateObject())
      {
        var subdivisions = country.Value.GetProperty("subdivisions").EnumerateArray()
            .Select(entry => new CalendarSubdivision(entry[0].GetString()!, entry[1].GetString()!)).ToArray();
        var fallback = country.Value.GetProperty("default").GetString()!;
        countries[country.Name] = new CountryEntry(
            country.Value.GetProperty("rows").GetInt32(),
            subdivisions,
            fallback.Length == 0 ? null : fallback,
            rules.TryGetProperty(country.Name, out var own) ? ReadRules(own.GetProperty("days")) : [],
            rules.TryGetProperty(country.Name, out var described) ? described.GetProperty("source").GetString() : null);
      }

      foreach (var country in rules.EnumerateObject().Where(country => !countries.ContainsKey(country.Name)))
      {
        countries[country.Name] = new CountryEntry(0, [], null, ReadRules(country.Value.GetProperty("days")), country.Value.GetProperty("source").GetString());
      }

      var regions = root.GetProperty("admin1");
      Admin1Source = regions.GetProperty("source").GetString()!;
      foreach (var region in regions.GetProperty("regions").EnumerateObject())
      {
        admin1[region.Name] = (region.Value[0].GetString()!, region.Value[1].GetString()!);
      }
    }

    using var days = JsonDocument.Parse(Read(zip, "religious.json"));
    foreach (var religion in new[] { "hindu", "buddhist" })
    {
      foreach (var entry in days.RootElement.GetProperty(religion).EnumerateArray())
      {
        var date = DateOnly.ParseExact(entry[0].GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (!religious.TryGetValue(date, out var list))
        {
          religious[date] = list = [];
        }

        list.Add(new CalendarDay(date, entry[1].GetString()!, CalendarDayKind.Religious, Religion: religion));
      }
    }
  }

  /// <summary>The pack embedded in the sidecar, opened once.</summary>
  public static CalendarPack Shipped => ShippedPack.Value;

  public int Format { get; }

  public string SourceName { get; }

  public string SourceVersion { get; }

  public string SourceLicence { get; }

  public string SourceUrl { get; }

  /// <summary>"python-holidays 0.104 (MIT)": the line that names the holiday source.</summary>
  public string SourceLine => $"{SourceName} {SourceVersion} ({SourceLicence})";

  public int FirstYear { get; }

  public int LastYear { get; }

  /// <summary>The SHA-256 of the generator script that wrote the pack (line ends as LF).</summary>
  public string GeneratorSha256 { get; }

  /// <summary>The SHA-256 of the generator's pinned requirements (line ends as LF).</summary>
  public string RequirementsSha256 { get; }

  public string Admin1Source { get; }

  /// <summary>The countries of the pack (ISO 3166-1 alpha-2).</summary>
  public IReadOnlyCollection<string> Countries => countries.Keys;

  /// <summary>How many countries' days have been read so far.</summary>
  public int LoadedCountries => loaded.Values.Count(entry => entry.IsValueCreated);

  public bool Knows(string country) => countries.TryGetValue(country, out var entry) && entry.Rows > 0;

  /// <summary>The number of holiday rows of a country in the pack.</summary>
  public int RowCount(string country) => countries.TryGetValue(country, out var entry) ? entry.Rows : 0;

  public IReadOnlyList<CalendarSubdivision> Subdivisions(string country) =>
      countries.TryGetValue(country, out var entry) ? entry.Subdivisions : [];

  /// <summary>A country's default subdivision: the region of its capital, or null when its national days apply there.</summary>
  public string? DefaultSubdivision(string country) => countries.TryGetValue(country, out var entry) ? entry.Default : null;

  public bool HasSubdivision(string country, string code) =>
      countries.TryGetValue(country, out var entry) && entry.Subdivisions.Any(subdivision => subdivision.Code == code);

  public string? SubdivisionName(string country, string code) =>
      countries.TryGetValue(country, out var entry) ? entry.Subdivisions.FirstOrDefault(subdivision => subdivision.Code == code)?.Name : null;

  /// <summary>The flag-day and tradition rules of a country, in table order.</summary>
  public IReadOnlyList<CalendarRule> Rules(string country) => countries.TryGetValue(country, out var entry) ? entry.Rules : [];

  /// <summary>The regulations and customs a country's rules were written from.</summary>
  public string? RuleSource(string country) => countries.TryGetValue(country, out var entry) ? entry.RuleSource : null;

  /// <summary>The country and subdivision of a Natural Earth admin-1 region (its adm1_code), or null when the nation's days apply there.</summary>
  public (string Country, string Subdivision)? Admin1(string adm1Code) =>
      admin1.TryGetValue(adm1Code, out var found) ? found : null;

  /// <summary>
  /// The subdivision of <paramref name="country"/> that a place id names: a Norwegian county
  /// (<c>no:county:NN</c>, the first two digits of the municipality number) or an admin-1 region
  /// (<c>admin1:&lt;adm1_code&gt;</c>). Null when the place is no subdivision of that country.
  /// </summary>
  public string? SubdivisionOfPlace(string placeId, string country)
  {
    if (placeId.StartsWith("no:county:", StringComparison.Ordinal))
    {
      var code = placeId["no:county:".Length..];
      return country == "NO" && HasSubdivision("NO", code) ? code : null;
    }

    if (placeId.StartsWith("admin1:", StringComparison.Ordinal) && Admin1(placeId["admin1:".Length..]) is { } region && region.Country == country)
    {
      return region.Subdivision;
    }

    return null;
  }

  /// <summary>The Hindu and Buddhist days on a date.</summary>
  public IReadOnlyList<CalendarDay> DaysOn(DateOnly date) => religious.TryGetValue(date, out var list) ? list : [];

  /// <summary>
  /// A country's public holidays and observances on a date (the national ones and those of the subdivision, without
  /// the national ones the subdivision does not keep), then its flag days and traditions. A flag day or tradition
  /// with the name of a public holiday of that date is left out; an observance with the name of a flag day or
  /// tradition of that date gives way to it.
  /// </summary>
  public IReadOnlyList<CalendarDay> DaysOn(DateOnly date, string country, string? subdivision)
  {
    if (!countries.TryGetValue(country, out var entry))
    {
      return [];
    }

    var ruled = entry.Rules.Where(rule => rule.DateIn(date.Year) == date).ToArray();
    var days = new List<CalendarDay>();
    if (entry.Rows > 0 && loaded.GetOrAdd(country, code => new Lazy<CountryDays>(() => Load(code))).Value.ByDate.TryGetValue(date, out var rows))
    {
      foreach (var row in rows)
      {
        if (row.Kind == CalendarDayKind.Observance && ruled.Any(rule => rule.Name == row.Name))
        {
          continue;
        }

        if (row.Subdivision.Length == 0)
        {
          if (subdivision is not null && rows.Any(other => other.Kind is null && other.Subdivision == subdivision && other.Name == row.Name))
          {
            continue;
          }

          days.Add(new CalendarDay(date, row.Name, row.Kind!.Value, country, LocalName: row.LocalName));
        }
        else if (row.Kind is { } kind && row.Subdivision == subdivision)
        {
          days.Add(new CalendarDay(date, row.Name, kind, country, Subdivision: subdivision, LocalName: row.LocalName));
        }
      }
    }

    foreach (var rule in ruled)
    {
      if (!days.Any(day => day.Kind == CalendarDayKind.Public && day.Name == rule.Name))
      {
        days.Add(new CalendarDay(date, rule.Name, rule.Kind, country));
      }
    }

    return days;
  }

  private static IReadOnlyList<CalendarRule> ReadRules(JsonElement days)
  {
    var rules = new List<CalendarRule>();
    foreach (var day in days.EnumerateArray())
    {
      var kind = day.GetProperty("kind").GetString() switch
      {
        "flag" => CalendarDayKind.Flag,
        "tradition" => CalendarDayKind.Tradition,
        var other => throw new InvalidDataException($"A calendar rule has the unknown kind '{other}'."),
      };
      var rule = new CalendarRule(
          day.GetProperty("name").GetString()!,
          kind,
          day.GetProperty("from").GetInt32(),
          day.TryGetProperty("to", out var to) ? to.GetInt32() : null);
      if (day.TryGetProperty("easter", out var easter))
      {
        rule = rule with { EasterOffset = easter.GetInt32() };
      }
      else if (day.TryGetProperty("weekday", out var weekday))
      {
        // The generator numbers weekdays from Monday (0) to Sunday (6).
        rule = rule with { Month = day.GetProperty("month").GetInt32(), Weekday = (DayOfWeek)((weekday.GetInt32() + 1) % 7), Nth = day.GetProperty("nth").GetInt32() };
      }
      else
      {
        rule = rule with { Month = day.GetProperty("month").GetInt32(), Day = day.GetProperty("day").GetInt32() };
      }

      if (day.TryGetProperty("every", out var every))
      {
        rule = rule with { Every = every[0].GetInt32(), Remainder = every[1].GetInt32() };
      }

      rules.Add(rule);
    }

    return rules;
  }

  private static byte[] Read(ZipArchive zip, string name)
  {
    var entry = zip.GetEntry(name) ?? throw new InvalidDataException($"The calendar pack has no {name}.");
    using var stream = entry.Open();
    using var copy = new MemoryStream((int)entry.Length);
    stream.CopyTo(copy);
    return copy.ToArray();
  }

  private CountryDays Load(string country)
  {
    byte[] json;
    lock (archiveLock)
    {
      using var zip = new ZipArchive(new MemoryStream(archive, writable: false), ZipArchiveMode.Read);
      json = Read(zip, $"countries/{country}.json");
    }

    var byDate = new Dictionary<DateOnly, List<Row>>();
    var names = new Dictionary<string, string>(StringComparer.Ordinal);
    string Intern(string value) => names.TryGetValue(value, out var known) ? known : names[value] = value;
    var reader = new Utf8JsonReader(json);
    while (reader.Read())
    {
      if (reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals("rows"))
      {
        continue;
      }

      reader.Read();
      while (reader.Read() && reader.TokenType == JsonTokenType.StartArray)
      {
        reader.Read();
        var date = DateOnly.ParseExact(reader.GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        reader.Read();
        var subdivision = Intern(reader.GetString()!);
        reader.Read();
        var kind = reader.GetString() switch
        {
          "public" => CalendarDayKind.Public,
          "observance" => CalendarDayKind.Observance,
          "school" => CalendarDayKind.School,
          NotHere => (CalendarDayKind?)null,
          var other => throw new InvalidDataException($"The calendar pack has the unknown kind '{other}' for {country}."),
        };
        reader.Read();
        var name = Intern(reader.GetString()!);
        reader.Read();
        var local = reader.GetString()!;
        reader.Read();
        if (!byDate.TryGetValue(date, out var list))
        {
          byDate[date] = list = [];
        }

        list.Add(new Row(subdivision, kind, name, local.Length == 0 ? null : Intern(local)));
      }

      break;
    }

    return new CountryDays(byDate.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray()));
  }

  private sealed record CountryEntry(int Rows, IReadOnlyList<CalendarSubdivision> Subdivisions, string? Default, IReadOnlyList<CalendarRule> Rules, string? RuleSource);

  /// <summary>One holiday row; a null kind says the national day of that name does not apply in the subdivision.</summary>
  private readonly record struct Row(string Subdivision, CalendarDayKind? Kind, string Name, string? LocalName);

  private sealed record CountryDays(Dictionary<DateOnly, Row[]> ByDate);
}
