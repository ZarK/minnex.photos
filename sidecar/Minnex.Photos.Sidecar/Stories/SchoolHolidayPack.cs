using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>The kinds of school breaks.</summary>
public enum SchoolBreakKind
{
  Autumn,
  Christmas,
  Winter,
  Easter,
  Summer,
  Other,
}

/// <summary>The ids and names of the break kinds, and the school year a date belongs to.</summary>
public static class SchoolBreakKinds
{
  private static readonly string[] IdTexts = ["autumn", "christmas", "winter", "easter", "summer", "other"];

  public static IReadOnlyList<string> Ids => IdTexts;

  public static string Id(SchoolBreakKind kind) => IdTexts[(int)kind];

  public static SchoolBreakKind? Parse(string? id)
  {
    var index = id is null ? -1 : Array.IndexOf(IdTexts, id);
    return index < 0 ? null : (SchoolBreakKind)index;
  }

  /// <summary>The name a break of this kind shows when its calendar gives none: "Autumn break", "Christmas holidays", …</summary>
  public static string Name(SchoolBreakKind kind) => kind switch
  {
    SchoolBreakKind.Autumn => "Autumn break",
    SchoolBreakKind.Christmas => "Christmas holidays",
    SchoolBreakKind.Winter => "Winter break",
    SchoolBreakKind.Easter => "Easter break",
    SchoolBreakKind.Summer => "Summer holidays",
    _ => "Day off",
  };

  /// <summary>
  /// The school year ("2026-27") a break belongs to: a school year runs from 1 August to 31 July, and
  /// summer holidays belong to the school year they end.
  /// </summary>
  public static string SchoolYearOf(DateOnly first, SchoolBreakKind kind)
  {
    var startYear = first.Month >= 8 ? first.Year : first.Year - 1;
    if (kind == SchoolBreakKind.Summer && first.Month is >= 6 and <= 8)
    {
      startYear = first.Year - 1;
    }

    return SchoolYear(startYear);
  }

  /// <summary>The school year a date falls in, from 1 August to 31 July.</summary>
  public static string SchoolYearOf(DateOnly date) => SchoolYear(date.Month >= 8 ? date.Year : date.Year - 1);

  /// <summary>"2026-27" for the school year that starts in 2026.</summary>
  public static string SchoolYear(int startYear) =>
      $"{startYear.ToString(CultureInfo.InvariantCulture)}-{((startYear + 1) % 100).ToString("D2", CultureInfo.InvariantCulture)}";

  /// <summary>The first calendar year of a school year such as "2026-27", or null for text that is not one.</summary>
  public static int? StartYear(string? schoolYear)
  {
    if (schoolYear is not { Length: 7 } || schoolYear[4] != '-'
        || !int.TryParse(schoolYear.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var start)
        || !int.TryParse(schoolYear.AsSpan(5, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var end)
        || (start + 1) % 100 != end)
    {
      return null;
    }

    return start;
  }
}

/// <summary>
/// A break of a school calendar: its first and last day off, in the regions it applies to (codes of
/// the dataset's region table, or a country code for a whole country), in one school year.
/// </summary>
public sealed record SchoolBreak(IReadOnlyList<string> Regions, string SchoolYear, SchoolBreakKind Kind, DateOnly First, DateOnly Last, string? Name, string Source)
{
  /// <summary>The name the break shows: its calendar's own, else the name of its kind.</summary>
  public string DisplayName => Name ?? SchoolBreakKinds.Name(Kind);

  public bool Contains(DateOnly date) => date >= First && date <= Last;
}

/// <summary>The first and last school day of a school year in a region; the last is null when it is not known.</summary>
public sealed record SchoolYearDays(string Region, string SchoolYear, DateOnly FirstDay, DateOnly? LastDay, string Source);

/// <summary>
/// A region of a school calendar dataset: a county, municipality, state, canton or school region,
/// with the region it lies in, its ISO 3166-2 code when it has one, and the groups it belongs to
/// (a Dutch school region, a Belgian language community).
/// </summary>
public sealed record SchoolRegion(string Code, string Name, string? Parent, string? Iso, IReadOnlyList<string> Groups)
{
  public string Country => Code.Length >= 2 ? Code[..2] : Code;
}

/// <summary>Where a dataset's rows come from: the publisher, the document and when it was read.</summary>
public sealed record SchoolCalendarSource(string Id, string Publisher, string Title, string Url, string Level, string Retrieved);

/// <summary>
/// One dataset of school calendars shipped with the application: regions, sources, the first and
/// last school day of school years and the breaks. The summer holidays between two school years with
/// known days are added when the dataset loads.
/// </summary>
public sealed class SchoolDataset
{
  private readonly Dictionary<string, List<SchoolBreak>> breaksByRegion = new(StringComparer.Ordinal);
  private readonly Dictionary<(string Region, string SchoolYear), SchoolYearDays> yearRows = [];
  private readonly HashSet<(string Region, string SchoolYear)> known = [];

  private SchoolDataset(
      string id,
      string title,
      string version,
      string licence,
      string attribution,
      IReadOnlyDictionary<string, SchoolRegion> regions,
      IReadOnlyDictionary<string, SchoolCalendarSource> sources,
      IReadOnlyList<SchoolYearDays> years,
      IReadOnlyList<SchoolBreak> breaks)
  {
    Id = id;
    Title = title;
    Version = version;
    Licence = licence;
    Attribution = attribution;
    Regions = regions;
    Sources = sources;
    Years = years;
    Breaks = breaks;
    foreach (var year in years)
    {
      yearRows[(year.Region, year.SchoolYear)] = year;
    }

    foreach (var entry in breaks)
    {
      foreach (var region in entry.Regions)
      {
        if (!breaksByRegion.TryGetValue(region, out var list))
        {
          list = [];
          breaksByRegion[region] = list;
        }

        list.Add(entry);
        known.Add((region, entry.SchoolYear));
      }
    }
  }

  public string Id { get; }

  public string Title { get; }

  public string Version { get; }

  public string Licence { get; }

  public string Attribution { get; }

  public IReadOnlyDictionary<string, SchoolRegion> Regions { get; }

  public IReadOnlyDictionary<string, SchoolCalendarSource> Sources { get; }

  public IReadOnlyList<SchoolYearDays> Years { get; }

  /// <summary>Every break, the derived summer holidays included.</summary>
  public IReadOnlyList<SchoolBreak> Breaks { get; }

  public IReadOnlyList<SchoolBreak> BreaksOf(string region) =>
      breaksByRegion.TryGetValue(region, out var list) ? list : Array.Empty<SchoolBreak>();

  /// <summary>Whether the region has its own first-and-last-day row for the school year: then its calendar is the whole of that year.</summary>
  public bool HasYear(string region, string schoolYear) => yearRows.ContainsKey((region, schoolYear));

  /// <summary>The region's first and last school day of the school year, or null.</summary>
  public SchoolYearDays? YearOf(string region, string schoolYear) => yearRows.GetValueOrDefault((region, schoolYear));

  /// <summary>Whether the dataset has breaks of the region in the school year; a first school day alone says nothing about its breaks.</summary>
  public bool Knows(string region, string schoolYear) => known.Contains((region, schoolYear));

  public static SchoolDataset Parse(Stream json)
  {
    using var document = JsonDocument.Parse(json);
    var root = document.RootElement;
    var id = Text(root, "dataset");
    var regions = new Dictionary<string, SchoolRegion>(StringComparer.Ordinal);
    foreach (var row in Rows(root, "regions", out var columns))
    {
      var code = Cell(row, columns, "code") ?? throw Invalid(id, "a region without a code");
      var groups = row[columns["groups"]].ValueKind == JsonValueKind.Array
          ? row[columns["groups"]].EnumerateArray().Select(group => group.GetString()!).ToArray()
          : [];
      regions[code] = new SchoolRegion(code, Cell(row, columns, "name") ?? code, Cell(row, columns, "parent"), Cell(row, columns, "iso"), groups);
    }

    var sources = new Dictionary<string, SchoolCalendarSource>(StringComparer.Ordinal);
    foreach (var row in Rows(root, "sources", out var columns))
    {
      var sourceId = Cell(row, columns, "id") ?? throw Invalid(id, "a source without an id");
      sources[sourceId] = new SchoolCalendarSource(
          sourceId,
          Cell(row, columns, "publisher") ?? string.Empty,
          Cell(row, columns, "title") ?? string.Empty,
          Cell(row, columns, "url") ?? string.Empty,
          Cell(row, columns, "level") ?? string.Empty,
          Cell(row, columns, "retrieved") ?? string.Empty);
    }

    var years = new List<SchoolYearDays>();
    if (root.TryGetProperty("years", out _))
    {
      foreach (var row in Rows(root, "years", out var columns))
      {
        var schoolYear = Cell(row, columns, "schoolYear") ?? string.Empty;
        years.Add(new SchoolYearDays(
            Known(Cell(row, columns, "region"), regions, id),
            SchoolBreakKinds.StartYear(schoolYear) is null ? throw Invalid(id, $"the school year '{schoolYear}'") : schoolYear,
            Day(Cell(row, columns, "firstDay"), id),
            Cell(row, columns, "lastDay") is { } last ? Day(last, id) : null,
            Source(Cell(row, columns, "source"), sources, id)));
      }
    }

    var breaks = new List<SchoolBreak>();
    foreach (var row in Rows(root, "breaks", out var columns))
    {
      var regionCodes = (Cell(row, columns, "regions") ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries)
          .Select(code => Known(code, regions, id)).ToArray();
      var kindText = Cell(row, columns, "kind");
      var kind = SchoolBreakKinds.Parse(kindText) ?? throw Invalid(id, $"the break kind '{kindText}'");
      var first = Day(Cell(row, columns, "first"), id);
      var last = Day(Cell(row, columns, "last"), id);
      var schoolYear = Cell(row, columns, "schoolYear") ?? SchoolBreakKinds.SchoolYearOf(first, kind);
      if (regionCodes.Length == 0 || last < first || SchoolBreakKinds.StartYear(schoolYear) is null)
      {
        throw Invalid(id, $"the break {first:yyyy-MM-dd}..{last:yyyy-MM-dd}");
      }

      breaks.Add(new SchoolBreak(regionCodes, schoolYear, kind, first, last, Cell(row, columns, "name"), Source(Cell(row, columns, "source"), sources, id)));
    }

    breaks.AddRange(Summers(years));
    return new SchoolDataset(id, Text(root, "title"), Text(root, "version"), Text(root, "licence"), Text(root, "attribution"), regions, sources, years, breaks);
  }

  /// <summary>
  /// The summer holidays of each region: from the day after a school year's last school day to the
  /// day before the next school year's first school day, when the dataset has both.
  /// </summary>
  private static IEnumerable<SchoolBreak> Summers(IReadOnlyList<SchoolYearDays> years)
  {
    var byKey = years.ToDictionary(year => (year.Region, year.SchoolYear));
    foreach (var year in years)
    {
      if (year.LastDay is not { } lastDay || SchoolBreakKinds.StartYear(year.SchoolYear) is not { } start
          || !byKey.TryGetValue((year.Region, SchoolBreakKinds.SchoolYear(start + 1)), out var next)
          || next.FirstDay <= lastDay.AddDays(1))
      {
        continue;
      }

      yield return new SchoolBreak([year.Region], year.SchoolYear, SchoolBreakKind.Summer, lastDay.AddDays(1), next.FirstDay.AddDays(-1), null, year.Source);
    }
  }

  private static IEnumerable<JsonElement[]> Rows(JsonElement root, string table, out Dictionary<string, int> columns)
  {
    if (!root.TryGetProperty(table, out var element) || !element.TryGetProperty("columns", out var names) || !element.TryGetProperty("rows", out var rows))
    {
      throw new InvalidDataException($"A school calendar dataset has no '{table}' table.");
    }

    columns = names.EnumerateArray().Select((name, index) => (Name: name.GetString()!, Index: index)).ToDictionary(column => column.Name, column => column.Index, StringComparer.Ordinal);
    var width = columns.Count;
    return rows.EnumerateArray().Select(row => row.ValueKind == JsonValueKind.Array && row.GetArrayLength() == width
        ? row.EnumerateArray().ToArray()
        : throw new InvalidDataException($"A row of the '{table}' table does not have {width.ToString(CultureInfo.InvariantCulture)} cells.")).ToArray();
  }

  private static string? Cell(JsonElement[] row, Dictionary<string, int> columns, string name) =>
      columns.TryGetValue(name, out var index) && row[index].ValueKind == JsonValueKind.String ? row[index].GetString() : null;

  private static string Text(JsonElement root, string name) =>
      root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : string.Empty;

  private static DateOnly Day(string? text, string dataset) =>
      DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
          ? day
          : throw Invalid(dataset, $"the date '{text}'");

  private static string Known(string? region, IReadOnlyDictionary<string, SchoolRegion> regions, string dataset) =>
      region is not null && (regions.ContainsKey(region) || region.Length == 2) ? region : throw Invalid(dataset, $"the region '{region}'");

  private static string Source(string? source, IReadOnlyDictionary<string, SchoolCalendarSource> sources, string dataset) =>
      source is not null && sources.ContainsKey(source) ? source : throw Invalid(dataset, $"the source '{source}'");

  private static InvalidDataException Invalid(string dataset, string what) => new($"The school calendar dataset '{dataset}' has {what}.");
}

/// <summary>
/// The school calendars shipped with the application: Norway's municipal and county calendars and
/// the OpenHolidays school holidays of their countries. Loaded once, on first use.
/// </summary>
public sealed class SchoolHolidayPack
{
  /// <summary>The region a Norwegian library uses when nothing says where home is: Oslo.</summary>
  public const string NorwayDefaultRegion = "NO-03";

  private const string ResourcePrefix = "Minnex.Photos.Sidecar.SchoolCalendars.";

  // The datasets in the order they answer: where one has a region's school year, the next ones are
  // not asked for it. Any further dataset file follows these, by name.
  private static readonly string[] FirstResources = ["school-holidays-no.json", "school-holidays-openholidays.json"];

  private static readonly Lazy<SchoolHolidayPack> ShippedPack = new(LoadShipped);

  private readonly Dictionary<string, SchoolRegion> regions = new(StringComparer.Ordinal);
  private readonly Dictionary<string, List<string>> byIso = new(StringComparer.Ordinal);
  private readonly HashSet<string> countries = new(StringComparer.Ordinal);

  public SchoolHolidayPack(IReadOnlyList<SchoolDataset> datasets)
  {
    ArgumentNullException.ThrowIfNull(datasets);
    Datasets = datasets;
    foreach (var dataset in datasets)
    {
      foreach (var region in dataset.Regions.Values)
      {
        regions.TryAdd(region.Code, region);
        countries.Add(region.Country);
        if (region.Iso is { } iso)
        {
          if (!byIso.TryGetValue(iso, out var list))
          {
            list = [];
            byIso[iso] = list;
          }

          if (!list.Contains(region.Code, StringComparer.Ordinal))
          {
            list.Add(region.Code);
          }
        }
      }

      foreach (var entry in dataset.Breaks)
      {
        foreach (var code in entry.Regions)
        {
          countries.Add(code[..2]);
        }
      }
    }
  }

  public static SchoolHolidayPack Shipped => ShippedPack.Value;

  public IReadOnlyList<SchoolDataset> Datasets { get; }

  /// <summary>The countries the pack has school calendars for.</summary>
  public IReadOnlySet<string> Countries => countries;

  public SchoolRegion? Region(string code) => regions.GetValueOrDefault(code);

  /// <summary>The pack's regions with an ISO 3166-2 code, for a position's first-level region.</summary>
  public IReadOnlyList<string> RegionsWithIso(string iso) => byIso.TryGetValue(iso, out var list) ? list : Array.Empty<string>();

  /// <summary>
  /// Whether a code names a region the user can choose as their school region: a region of the pack,
  /// a Norwegian municipality (NO and its four-digit number) in a county of the pack, or a country of
  /// the pack.
  /// </summary>
  public bool IsRegionCode(string code) =>
      regions.ContainsKey(code)
      || (code.Length == 2 && countries.Contains(code))
      || (IsNorwegianMunicipality(code) && regions.ContainsKey(code[..5]));

  /// <summary>
  /// The regions a code stands in, most specific first: the region, the regions it lies in, the
  /// groups of each, and last the country. A Norwegian municipality lies in the county of its
  /// number's first two digits.
  /// </summary>
  public IReadOnlyList<string> Chain(string code)
  {
    var chain = new List<string>();
    var groups = new List<string>();
    var current = code;
    while (current is not null && current.Length > 2 && !chain.Contains(current, StringComparer.Ordinal))
    {
      chain.Add(current);
      var region = regions.GetValueOrDefault(current);
      if (region is not null)
      {
        groups.AddRange(region.Groups.Where(group => !groups.Contains(group, StringComparer.Ordinal)));
      }

      current = region?.Parent ?? (IsNorwegianMunicipality(current) ? current[..5] : null);
    }

    chain.AddRange(groups.Where(group => !chain.Contains(group, StringComparer.Ordinal)));
    if (code.Length >= 2 && !chain.Contains(code[..2], StringComparer.Ordinal))
    {
      chain.Add(code[..2]);
    }

    return chain;
  }

  /// <summary>The region a country's library uses when nothing says where home is: Oslo for Norway; none elsewhere.</summary>
  public static string? DefaultRegion(string? country) => country == "NO" ? NorwayDefaultRegion : null;

  public static bool IsNorwegianMunicipality(string code) =>
      code.Length == 7 && code.StartsWith("NO-", StringComparison.Ordinal) && code.AsSpan(3).IndexOfAnyExceptInRange('0', '9') < 0;

  private static SchoolHolidayPack LoadShipped()
  {
    var assembly = Assembly.GetExecutingAssembly();
    var embedded = assembly.GetManifestResourceNames()
        .Where(name => name.StartsWith(ResourcePrefix, StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.Ordinal))
        .Select(name => name[ResourcePrefix.Length..])
        .ToHashSet(StringComparer.Ordinal);
    var missing = FirstResources.Where(name => !embedded.Contains(name)).ToArray();
    if (missing.Length > 0)
    {
      throw new InvalidOperationException($"The embedded school calendar datasets {string.Join(", ", missing)} are missing.");
    }

    var datasets = new List<SchoolDataset>();
    foreach (var name in FirstResources.Concat(embedded.Except(FirstResources).Order(StringComparer.Ordinal)))
    {
      using var stream = assembly.GetManifestResourceStream(ResourcePrefix + name)!;
      datasets.Add(SchoolDataset.Parse(stream));
    }

    return new SchoolHolidayPack(datasets);
  }
}
