using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Minnex.Photos.Sidecar.Stories;

namespace Minnex.Photos.Sidecar;

/// <summary>An inclusive axis-aligned geographic bounding box in WGS 84 decimal degrees.</summary>
public readonly record struct GeoBox(double MinLat, double MinLon, double MaxLat, double MaxLon)
{
  public bool Contains(double lat, double lon) =>
      lat >= MinLat && lat <= MaxLat && lon >= MinLon && lon <= MaxLon;

  public bool Contains(GeoPoint point) => Contains(point.Latitude, point.Longitude);
}

/// <summary>
/// Declarative specification of a country's offline place/address/trail gazetteer packs and its automatic
/// download eligibility rules.
/// </summary>
/// <param name="CountryCode">ISO 3166-1 alpha-2 country code (for example <c>"NO"</c>, <c>"FR"</c>, <c>"CH"</c>).</param>
/// <param name="CountryName">Human-readable country name.</param>
/// <param name="DisplayName">Label shown in setup and settings for this country's place &amp; trail bundle.</param>
/// <param name="PackIds">Minnex Node pack IDs installed together for this country.</param>
/// <param name="UrbanOnlyExemptionBox">
/// Optional capital/metro bounding box where visiting photographers with only a handful of city photos do not
/// trigger an automatic download. Null disables the urban-only exemption (any photo in the country qualifies).
/// </param>
/// <param name="MinCellsToBypassUrbanExemption">
/// Distinct <see cref="MapCell"/> count in the country that bypasses <paramref name="UrbanOnlyExemptionBox"/> for
/// visitors. Ignored when &lt;= 0.
/// </param>
public sealed record CountryGazetteerSpec(
    string CountryCode,
    string CountryName,
    string DisplayName,
    IReadOnlyList<string> PackIds,
    GeoBox? UrbanOnlyExemptionBox,
    int MinCellsToBypassUrbanExemption);

/// <summary>
/// Registry of country-specific offline place, address, peak, cabin, and trail gazetteer packs and the pure
/// eligibility engine that decides when automatic detailed map downloads should install them.
/// </summary>
/// <remarks>
/// To add another country gazetteer later — for example France (<c>FR</c>: IGN BD TOPO + BAN for Chamonix/Alps),
/// Switzerland (<c>CH</c>: swisstopo <c>swissNAMES3D</c>), Austria (<c>AT</c>), or OSM regional peak/trail packs —
/// register a single <see cref="CountryGazetteerSpec"/> entry in <see cref="All"/> (and its matching
/// <see cref="SetupFeatureCatalog.RegionPackSpec"/> in <see cref="SetupFeatureCatalog.MapRegions"/>) without
/// changing <see cref="DetailedMaps"/> or <c>Program.cs</c>.
/// </remarks>
public static class CountryGazetteers
{
  /// <summary>
  /// Central Oslo metro box (<c>lat</c> in <c>[59.82, 60.02]</c>, <c>lon</c> in <c>[10.60, 10.90]</c>).
  /// Weekend city visitors who only photograph central Oslo avoid downloading 349 MB of Kartverket data, while
  /// visitors heading into Norwegian nature, mountains, fjords, or across 3+ Norwegian map cells get it automatically.
  /// </summary>
  public static readonly GeoBox OsloMetroExemptionBox = new(59.82, 10.60, 60.02, 10.90);

  /// <summary>Registered country gazetteer specifications in canonical catalog order.</summary>
  public static readonly IReadOnlyList<CountryGazetteerSpec> All =
  [
    new CountryGazetteerSpec(
        CountryCode: "NO",
        CountryName: "Norway",
        DisplayName: "Norway place names, addresses & trails",
        PackIds: ["places-no-names", "places-no-addresses", "places-no-trails"],
        UrbanOnlyExemptionBox: OsloMetroExemptionBox,
        MinCellsToBypassUrbanExemption: 3),
  ];

  private static readonly IReadOnlyDictionary<string, CountryGazetteerSpec> ByCountryCode =
      All.ToDictionary(spec => spec.CountryCode, StringComparer.OrdinalIgnoreCase);

  /// <summary>Looks up a country gazetteer specification by ISO 3166-1 alpha-2 country code.</summary>
  public static CountryGazetteerSpec? FindByCountryCode(string? countryCode) =>
      NormalizeCountryCode(countryCode) is { } code && ByCountryCode.TryGetValue(code, out var spec)
          ? spec
          : null;

  /// <summary>
  /// Evaluates which registered country gazetteers are eligible for automatic installation given the library's
  /// photo coordinates, offline Natural Earth <paramref name="adminRegions"/>, and optional user
  /// <paramref name="homeCountryCode"/>.
  /// </summary>
  /// <remarks>
  /// A registered country qualifies when the library has at least one photo in that country AND any of:
  /// <list type="number">
  ///   <item><description><paramref name="homeCountryCode"/> matches the country.</description></item>
  ///   <item><description>The country has no <see cref="CountryGazetteerSpec.UrbanOnlyExemptionBox"/>, or at least one photo in the country lies outside that box.</description></item>
  ///   <item><description>Photos in the country span at least <see cref="CountryGazetteerSpec.MinCellsToBypassUrbanExemption"/> distinct <see cref="MapCell"/>s.</description></item>
  /// </list>
  /// </remarks>
  public static IReadOnlyList<CountryGazetteerSpec> EvaluateEligibleCountries(
      IReadOnlyCollection<GeoPoint> photoPositions,
      AdminRegions adminRegions,
      string? homeCountryCode)
  {
    if (photoPositions is null || photoPositions.Count == 0 || adminRegions is null || All.Count == 0)
    {
      return Array.Empty<CountryGazetteerSpec>();
    }

    var normalizedHome = NormalizeCountryCode(homeCountryCode);
    var eligibleCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var cellsByCountry = new Dictionary<string, HashSet<MapCell>>(StringComparer.OrdinalIgnoreCase);
    var seenPositions = new HashSet<(double Lat, double Lon)>();

    foreach (var point in photoPositions)
    {
      if (!double.IsFinite(point.Latitude) || !double.IsFinite(point.Longitude) || point.IsNullIsland)
      {
        continue;
      }

      if (!seenPositions.Add((point.Latitude, point.Longitude)))
      {
        continue;
      }

      var region = adminRegions.Nearby(point.Latitude, point.Longitude);
      var countryCode = region?.CountryCode;
      if (countryCode is null || !ByCountryCode.TryGetValue(countryCode, out var spec))
      {
        continue;
      }

      if (eligibleCodes.Contains(spec.CountryCode))
      {
        continue;
      }

      if (normalizedHome is not null && string.Equals(normalizedHome, spec.CountryCode, StringComparison.OrdinalIgnoreCase))
      {
        eligibleCodes.Add(spec.CountryCode);
      }
      else if (spec.UrbanOnlyExemptionBox is not { } exemptionBox || !exemptionBox.Contains(point))
      {
        eligibleCodes.Add(spec.CountryCode);
      }
      else if (spec.MinCellsToBypassUrbanExemption > 0)
      {
        if (!cellsByCountry.TryGetValue(spec.CountryCode, out var cells))
        {
          cellsByCountry[spec.CountryCode] = cells = new HashSet<MapCell>();
        }

        cells.Add(MapCell.Of(point.Latitude, point.Longitude));
        if (cells.Count >= spec.MinCellsToBypassUrbanExemption)
        {
          eligibleCodes.Add(spec.CountryCode);
        }
      }

      if (eligibleCodes.Count == All.Count)
      {
        break;
      }
    }

    if (eligibleCodes.Count == 0)
    {
      return Array.Empty<CountryGazetteerSpec>();
    }

    return All.Where(spec => eligibleCodes.Contains(spec.CountryCode)).ToArray();
  }

  /// <summary>
  /// Reads distinct own-position GPS coordinates of active, shown photos from the library database.
  /// Unlike <see cref="MapAreas.OfPhotos"/>, this preserves exact coordinates (needed for metro exemption boxes)
  /// and includes areas already covered by installed street-map packs.
  /// </summary>
  public static IReadOnlyList<GeoPoint> ReadPhotoPositions(string databasePath)
  {
    if (string.IsNullOrWhiteSpace(databasePath) || !File.Exists(databasePath))
    {
      return Array.Empty<GeoPoint>();
    }

    try
    {
      using var connection = PipelineSqlite.OpenRead(databasePath);
      return ReadPhotoPositions(connection);
    }
    catch (Exception ex) when (ex is SqliteException or IOException)
    {
      return Array.Empty<GeoPoint>();
    }
  }

  /// <summary>Reads distinct own-position GPS coordinates of active, shown photos from an open SQLite connection.</summary>
  public static IReadOnlyList<GeoPoint> ReadPhotoPositions(SqliteConnection connection)
  {
    ArgumentNullException.ThrowIfNull(connection);

    using (var check = connection.CreateCommand())
    {
      check.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('item_places', 'minnex_items');";
      if (Convert.ToInt64(check.ExecuteScalar(), CultureInfo.InvariantCulture) < 2)
      {
        return Array.Empty<GeoPoint>();
      }
    }

    bool flaggedHidden = false;
    var checkedKeptOut = new HashSet<string>(StringComparer.Ordinal);
    try
    {
      using (var flagCommand = connection.CreateCommand())
      {
        flagCommand.CommandText = $"SELECT {ShownItems.FlaggedHidden};";
        flaggedHidden = Convert.ToInt64(flagCommand.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
      }

      using var keptCommand = connection.CreateCommand();
      keptCommand.CommandText = ShownItems.CheckedKeptOutSet + ";";
      using var keptReader = keptCommand.ExecuteReader();
      while (keptReader.Read())
      {
        checkedKeptOut.Add(keptReader.GetString(0));
      }
    }
    catch (SqliteException)
    {
      // Minimal test schemas may not include optional sensitivity/hiding tables; fall back to active minnex_items.
      flaggedHidden = false;
      checkedKeptOut.Clear();
    }

    var points = new List<GeoPoint>();
    var seen = new HashSet<(double Lat, double Lon)>();
    using var command = connection.CreateCommand();
    command.CommandText = flaggedHidden
        ? """
          SELECT ip.minnex_item_id, ip.latitude, ip.longitude
          FROM item_places AS ip
          INNER JOIN minnex_items AS m ON m.id = ip.minnex_item_id AND m.state = 'active'
          WHERE ip.own_position = 1
            AND ip.latitude IS NOT NULL
            AND ip.longitude IS NOT NULL
            AND (EXISTS (SELECT 1 FROM item_sensitivity AS s WHERE s.minnex_item_id = m.id AND s.assessed = 1)
                 OR EXISTS (SELECT 1 FROM sensitive_content_overrides AS o WHERE o.minnex_item_id = m.id AND o.override_state <> 'sensitive'));
          """
        : """
          SELECT ip.minnex_item_id, ip.latitude, ip.longitude
          FROM item_places AS ip
          INNER JOIN minnex_items AS m ON m.id = ip.minnex_item_id AND m.state = 'active'
          WHERE ip.own_position = 1
            AND ip.latitude IS NOT NULL
            AND ip.longitude IS NOT NULL;
          """;

    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var itemId = reader.GetString(0);
      if (checkedKeptOut.Contains(itemId))
      {
        continue;
      }

      var lat = reader.GetDouble(1);
      var lon = reader.GetDouble(2);
      if (double.IsFinite(lat) && double.IsFinite(lon) && !(lat == 0 && lon == 0) && seen.Add((lat, lon)))
      {
        points.Add(new GeoPoint(lat, lon));
      }
    }

    return points;
  }

  /// <summary>
  /// Reads the explicitly stored <see cref="IntentSettings.HomeCountry"/> value from <c>library_settings</c>,
  /// returning <c>null</c> when the user has not stored a home country (rather than falling back to the calendar
  /// default of <c>"NO"</c>).
  /// </summary>
  public static string? ReadExplicitHomeCountry(string? databasePath)
  {
    if (string.IsNullOrWhiteSpace(databasePath) || !File.Exists(databasePath))
    {
      return null;
    }

    try
    {
      using var connection = PipelineSqlite.OpenRead(databasePath);
      using var tableCheck = connection.CreateCommand();
      tableCheck.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'library_settings';";
      if (tableCheck.ExecuteScalar() is null)
      {
        return null;
      }

      using var command = connection.CreateCommand();
      command.CommandText = "SELECT value FROM library_settings WHERE key = $key;";
      command.Parameters.AddWithValue("$key", IntentSettings.HomeCountry);
      if (command.ExecuteScalar() is not string raw || string.IsNullOrWhiteSpace(raw))
      {
        return null;
      }

      using var doc = JsonDocument.Parse(raw);
      return doc.RootElement.ValueKind == JsonValueKind.String
          ? NormalizeCountryCode(doc.RootElement.GetString())
          : null;
    }
    catch (Exception ex) when (ex is SqliteException or JsonException or IOException)
    {
      return null;
    }
  }

  /// <summary>
  /// Resolves the library's effective home country: explicitly stored <c>days.homeCountry</c> when present,
  /// otherwise inferred from the host OS locale/region (never defaulting blindly to <c>"NO"</c>).
  /// </summary>
  public static string? ReadHomeCountry(string? databasePath) =>
      ReadExplicitHomeCountry(databasePath) ?? DetectSystemCountryCode();

  /// <summary>
  /// Resolves the user's country code for setup recommendations from explicit <paramref name="explicitHomeCountry"/>,
  /// request <paramref name="acceptLanguage"/>, and OS culture/region settings.
  /// </summary>
  public static string? ResolveUserCountryCode(
      string? explicitHomeCountry,
      string? acceptLanguage = null,
      string? systemCultureName = null,
      string? systemRegionCode = null)
  {
    if (NormalizeCountryCode(explicitHomeCountry) is { } explicitCode)
    {
      return explicitCode;
    }

    var effectiveCulture = systemCultureName ?? CultureInfo.CurrentCulture.Name;
    var effectiveRegion = systemRegionCode ?? (systemCultureName is null ? TryReadCurrentRegionCode() : null);

    if (IsNorwegianLocale(acceptLanguage)
        || IsNorwegianLocale(effectiveCulture)
        || string.Equals(NormalizeCountryCode(effectiveRegion), "NO", StringComparison.OrdinalIgnoreCase))
    {
      return "NO";
    }

    return DetectCountryCodeFromLocale(acceptLanguage)
        ?? DetectCountryCodeFromLocale(effectiveCulture)
        ?? NormalizeCountryCode(effectiveRegion);
  }

  /// <summary>
  /// True when a BCP-47 locale tag or HTTP <c>Accept-Language</c> header indicates Norway
  /// (<c>nb</c>, <c>nn</c>, <c>no</c>, <c>*-NO</c>, or ICU <c>@rg=no</c>).
  /// </summary>
  public static bool IsNorwegianLocale(string? localeOrAcceptLanguage)
  {
    if (string.IsNullOrWhiteSpace(localeOrAcceptLanguage))
    {
      return false;
    }

    foreach (var rawTag in ParseLanguageTags(localeOrAcceptLanguage))
    {
      if (IsNorwegianLocaleTag(rawTag))
      {
        return true;
      }
    }

    return false;
  }

  /// <summary>Extracts a 2-letter ISO 3166-1 alpha-2 country code from a locale tag or Accept-Language header, if present.</summary>
  public static string? DetectCountryCodeFromLocale(string? localeOrAcceptLanguage)
  {
    if (string.IsNullOrWhiteSpace(localeOrAcceptLanguage))
    {
      return null;
    }

    foreach (var rawTag in ParseLanguageTags(localeOrAcceptLanguage))
    {
      if (IsNorwegianLocaleTag(rawTag))
      {
        return "NO";
      }

      if (ExtractRegionSubtag(rawTag) is { } region)
      {
        return region;
      }
    }

    return null;
  }

  /// <summary>Detects a 2-letter country code from the host OS culture/region, or <c>null</c> under invariant/POSIX locales.</summary>
  public static string? DetectSystemCountryCode()
  {
    var cultureName = CultureInfo.CurrentCulture.Name;
    if (IsNorwegianLocale(cultureName))
    {
      return "NO";
    }

    var regionCode = TryReadCurrentRegionCode();
    if (string.Equals(regionCode, "NO", StringComparison.OrdinalIgnoreCase))
    {
      return "NO";
    }

    return DetectCountryCodeFromLocale(cultureName) ?? regionCode;
  }

  private static string? TryReadCurrentRegionCode()
  {
    try
    {
      var culture = CultureInfo.CurrentCulture;
      if (string.IsNullOrEmpty(culture.Name) || culture.IsNeutralCulture)
      {
        return null;
      }

      var code = new RegionInfo(culture.Name).TwoLetterISORegionName;
      return NormalizeCountryCode(code);
    }
    catch (ArgumentException)
    {
      return null;
    }
  }

  private static IEnumerable<string> ParseLanguageTags(string header)
  {
    foreach (var entry in header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
      var semi = entry.IndexOf(';');
      if (semi >= 0)
      {
        var paramsSpan = entry.AsSpan(semi + 1);
        if (IsZeroQuality(paramsSpan))
        {
          continue;
        }

        var tag = entry[..semi].Trim();
        if (tag.Length > 0)
        {
          yield return tag;
        }
      }
      else if (entry.Length > 0)
      {
        yield return entry;
      }
    }
  }

  private static bool IsZeroQuality(ReadOnlySpan<char> parameters)
  {
    foreach (var range in parameters.Split(';'))
    {
      var part = parameters[range].Trim();
      if (part.Length >= 2 && (part[0] == 'q' || part[0] == 'Q') && part[1] == '=')
      {
        if (double.TryParse(part[2..].Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var q) && q <= 0)
        {
          return true;
        }
      }
    }

    return false;
  }

  private static bool IsNorwegianLocaleTag(string tag)
  {
    var at = tag.IndexOf('@');
    if (at >= 0)
    {
      var modifier = tag[(at + 1)..];
      if (modifier.Contains("rg=no", StringComparison.OrdinalIgnoreCase))
      {
        return true;
      }

      tag = tag[..at];
    }

    var dot = tag.IndexOf('.');
    if (dot >= 0)
    {
      tag = tag[..dot];
    }

    var normalized = tag.Replace('_', '-');
    var parts = normalized.Split('-', StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length == 0)
    {
      return false;
    }

    var lang = parts[0];
    if (lang.Equals("nb", StringComparison.OrdinalIgnoreCase)
        || lang.Equals("nn", StringComparison.OrdinalIgnoreCase)
        || lang.Equals("no", StringComparison.OrdinalIgnoreCase))
    {
      return true;
    }

    for (var i = 1; i < parts.Length; i++)
    {
      var subtag = parts[i];
      if (subtag.Length == 1)
      {
        break;
      }

      if (subtag.Length == 2 && subtag.Equals("NO", StringComparison.OrdinalIgnoreCase))
      {
        return true;
      }
    }

    return false;
  }

  private static string? ExtractRegionSubtag(string tag)
  {
    var at = tag.IndexOf('@');
    if (at >= 0)
    {
      var modifier = tag[(at + 1)..];
      var rgIndex = modifier.IndexOf("rg=", StringComparison.OrdinalIgnoreCase);
      if (rgIndex >= 0 && rgIndex + 5 <= modifier.Length)
      {
        var candidate = NormalizeCountryCode(modifier.Substring(rgIndex + 3, 2));
        if (candidate is not null)
        {
          return candidate;
        }
      }

      tag = tag[..at];
    }

    var dot = tag.IndexOf('.');
    if (dot >= 0)
    {
      tag = tag[..dot];
    }

    var parts = tag.Replace('_', '-').Split('-', StringSplitOptions.RemoveEmptyEntries);
    for (var i = 1; i < parts.Length; i++)
    {
      var subtag = parts[i];
      if (subtag.Length == 1)
      {
        break;
      }

      if (subtag.Length == 2 && NormalizeCountryCode(subtag) is { } region)
      {
        return region;
      }
    }

    return null;
  }

  internal static string? NormalizeCountryCode(string? raw)
  {
    if (string.IsNullOrWhiteSpace(raw))
    {
      return null;
    }

    var trimmed = raw.Trim().ToUpperInvariant();
    return trimmed.Length == 2
        && char.IsAsciiLetterUpper(trimmed[0])
        && char.IsAsciiLetterUpper(trimmed[1])
        && !string.Equals(trimmed, "IV", StringComparison.Ordinal)
        ? trimmed
        : null;
  }
}

/// <summary>Summary of one <see cref="CountryGazetteerSync.CheckAsync"/> run.</summary>
public sealed record CountryGazetteerSyncResult(
    IReadOnlyList<CountryGazetteerSpec> EligibleCountries,
    IReadOnlyList<string> StartedPacks,
    IReadOnlyList<string> InstalledPacks,
    IReadOnlyList<string> FailedPacks)
{
  public static readonly CountryGazetteerSyncResult Empty = new(
      Array.Empty<CountryGazetteerSpec>(),
      Array.Empty<string>(),
      Array.Empty<string>(),
      Array.Empty<string>());
}

/// <summary>
/// Coordinates automatic installation of eligible country gazetteer packs through <see cref="IPackManager"/> when
/// automatic detailed map downloads are enabled, watches pending installs until Minnex Node activates them, and
/// invokes the geodata refresh / place re-naming callback once newly installed packs are ready.
/// </summary>
public sealed class CountryGazetteerSync : IDisposable
{
  private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(3);
  private static readonly TimeSpan DefaultMaxWait = TimeSpan.FromHours(2);
  private const int MaxConsecutiveUnreachablePolls = 20;

  private readonly string databasePath;
  private readonly GeodataService geodata;
  private readonly IPackManager packManager;
  private readonly bool networkEnabled;
  private readonly Func<string?> readHomeCountry;
  private readonly Func<IReadOnlyCollection<GeoPoint>> readPhotoPositions;
  private readonly Func<CancellationToken, Task> onPacksInstalled;
  private readonly TimeSpan pollInterval;
  private readonly TimeSpan maxWait;
  private readonly SemaphoreSlim checkGate = new(1, 1);
  private readonly object stateGate = new();
  private readonly HashSet<string> pendingPacks = new(StringComparer.Ordinal);
  private readonly HashSet<string> installedPendingRefresh = new(StringComparer.Ordinal);
  private readonly HashSet<string> completedPacks = new(StringComparer.Ordinal);
  private readonly HashSet<string> failedPacksThisSession = new(StringComparer.Ordinal);
  private readonly CancellationTokenSource stopping = new();
  private Task? watcherTask;
  private bool disposed;

  public CountryGazetteerSync(
      string databasePath,
      GeodataService geodata,
      IPackManager packManager,
      bool networkEnabled = true,
      Func<string?>? readHomeCountry = null,
      Func<CancellationToken, Task>? onPacksInstalled = null,
      Func<IReadOnlyCollection<GeoPoint>>? readPhotoPositions = null,
      TimeSpan? pollInterval = null,
      TimeSpan? maxWait = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.geodata = geodata ?? throw new ArgumentNullException(nameof(geodata));
    this.packManager = packManager ?? throw new ArgumentNullException(nameof(packManager));
    this.networkEnabled = networkEnabled;
    this.readHomeCountry = readHomeCountry ?? (() => CountryGazetteers.ReadHomeCountry(databasePath));
    this.readPhotoPositions = readPhotoPositions ?? (() => CountryGazetteers.ReadPhotoPositions(databasePath));
    this.onPacksInstalled = onPacksInstalled ?? DefaultRefreshAsync;
    this.pollInterval = pollInterval ?? DefaultPollInterval;
    this.maxWait = maxWait ?? DefaultMaxWait;
  }

  /// <summary>Active background completion watcher task, if any (for deterministic test awaiting).</summary>
  internal Task Watching
  {
    get
    {
      lock (stateGate)
      {
        return watcherTask ?? Task.CompletedTask;
      }
    }
  }

  /// <summary>
  /// Evaluates all library photo positions against registered country gazetteers and starts any missing eligible
  /// packs via Minnex Node, skipping packs that are already installed, installing, or failed earlier this session.
  /// </summary>
  public async Task<CountryGazetteerSyncResult> CheckAsync(CancellationToken cancellationToken)
  {
    if (!networkEnabled || Volatile.Read(ref disposed))
    {
      return CountryGazetteerSyncResult.Empty;
    }

    using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token, cancellationToken);
    var token = linked.Token;

    await checkGate.WaitAsync(token).ConfigureAwait(false);
    try
    {
      if (Volatile.Read(ref disposed))
      {
        return CountryGazetteerSyncResult.Empty;
      }

      AdminRegions? adminRegions;
      try
      {
        adminRegions = await geodata.Regions.WaitAsync(token).ConfigureAwait(false);
      }
      catch (OperationCanceledException) when (token.IsCancellationRequested)
      {
        throw;
      }
      catch
      {
        return CountryGazetteerSyncResult.Empty;
      }

      if (adminRegions is null)
      {
        return CountryGazetteerSyncResult.Empty;
      }

      var positions = await Task.Run(() =>
      {
        using var _ = PipelineSqlite.BeginBackgroundScope();
        return readPhotoPositions();
      }, token).ConfigureAwait(false);

      if (positions.Count == 0)
      {
        return CountryGazetteerSyncResult.Empty;
      }

      var homeCountry = readHomeCountry();
      var eligible = CountryGazetteers.EvaluateEligibleCountries(positions, adminRegions, homeCountry);
      if (eligible.Count == 0)
      {
        return CountryGazetteerSyncResult.Empty;
      }

      var listing = await packManager.ListPacksAsync(token).ConfigureAwait(false);
      if (!listing.Reachable)
      {
        return new CountryGazetteerSyncResult(
            eligible,
            Array.Empty<string>(),
            Array.Empty<string>(),
            Array.Empty<string>());
      }

      var packLookup = listing.Packs.ToDictionary(pack => pack.Id, StringComparer.Ordinal);
      var started = new List<string>();
      var installedNow = new List<string>();
      var failed = new List<string>();

      foreach (var spec in eligible)
      {
        foreach (var packId in spec.PackIds)
        {
          token.ThrowIfCancellationRequested();

          var shouldInstall = false;
          lock (stateGate)
          {
            var liveState = packLookup.TryGetValue(packId, out var live) ? live.State : "not-installed";
            if (string.Equals(liveState, "installed", StringComparison.OrdinalIgnoreCase))
            {
              if (pendingPacks.Remove(packId))
              {
                installedPendingRefresh.Add(packId);
                installedNow.Add(packId);
              }

              completedPacks.Add(packId);
            }
            else if (string.Equals(liveState, "installing", StringComparison.OrdinalIgnoreCase))
            {
              pendingPacks.Add(packId);
            }
            else if (IsTerminalOrGated(liveState))
            {
              pendingPacks.Remove(packId);
              failedPacksThisSession.Add(packId);
            }
            else if (!failedPacksThisSession.Contains(packId)
                && !pendingPacks.Contains(packId)
                && !completedPacks.Contains(packId))
            {
              shouldInstall = true;
            }
          }

          if (!shouldInstall)
          {
            continue;
          }

          PackActionOutcome outcome;
          try
          {
            outcome = await packManager.InstallPackAsync(packId, token).ConfigureAwait(false);
          }
          catch (OperationCanceledException) when (token.IsCancellationRequested)
          {
            throw;
          }
          catch (Exception ex)
          {
            outcome = new PackActionOutcome(false, "error", ex.Message);
          }

          lock (stateGate)
          {
            if (outcome.Ok && string.Equals(outcome.State, "installed", StringComparison.OrdinalIgnoreCase))
            {
              pendingPacks.Remove(packId);
              completedPacks.Add(packId);
              installedPendingRefresh.Add(packId);
              installedNow.Add(packId);
            }
            else if (outcome.Ok && string.Equals(outcome.State, "installing", StringComparison.OrdinalIgnoreCase))
            {
              pendingPacks.Add(packId);
              started.Add(packId);
            }
            else
            {
              pendingPacks.Remove(packId);
              failedPacksThisSession.Add(packId);
              failed.Add(packId);
              Console.Error.WriteLine($"Automatic gazetteer pack '{packId}' could not start ({outcome.State}): {outcome.Error}");
            }
          }
        }
      }

      if (TakeReadyToRefresh())
      {
        await InvokeOnPacksInstalledAsync(token).ConfigureAwait(false);
      }

      lock (stateGate)
      {
        if (pendingPacks.Count > 0 && !disposed)
        {
          EnsureWatcherRunningLocked();
        }
      }

      return new CountryGazetteerSyncResult(eligible, started, installedNow, failed);
    }
    finally
    {
      checkGate.Release();
    }
  }

  public void Dispose()
  {
    lock (stateGate)
    {
      if (disposed)
      {
        return;
      }

      disposed = true;
    }

    stopping.Cancel();
    stopping.Dispose();
  }

  private void EnsureWatcherRunningLocked()
  {
    if (watcherTask is { IsCompleted: false } || disposed)
    {
      return;
    }

    var token = stopping.Token;
    watcherTask = Task.Run(() => WatchPendingAsync(token), CancellationToken.None);
  }

  private async Task WatchPendingAsync(CancellationToken cancellationToken)
  {
    using var _ = PipelineSqlite.BeginBackgroundScope();
    var startedAt = Environment.TickCount64;
    var unreachableStreak = 0;

    try
    {
      while (!cancellationToken.IsCancellationRequested)
      {
        await Task.Delay(pollInterval, cancellationToken).ConfigureAwait(false);

        string[] pendingSnapshot;
        lock (stateGate)
        {
          pendingSnapshot = pendingPacks.ToArray();
        }

        if (pendingSnapshot.Length == 0)
        {
          if (TakeReadyToRefresh())
          {
            await InvokeOnPacksInstalledAsync(cancellationToken).ConfigureAwait(false);
          }

          return;
        }

        ManagedPackListing listing;
        try
        {
          listing = await packManager.ListPacksAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
          return;
        }
        catch (Exception ex)
        {
          Console.Error.WriteLine($"Automatic gazetteer poll failed: {ex.Message}");
          unreachableStreak++;
          if (unreachableStreak >= MaxConsecutiveUnreachablePolls)
          {
            return;
          }

          continue;
        }

        if (!listing.Reachable)
        {
          unreachableStreak++;
          if (unreachableStreak >= MaxConsecutiveUnreachablePolls)
          {
            return;
          }

          continue;
        }

        unreachableStreak = 0;
        var packLookup = listing.Packs.ToDictionary(pack => pack.Id, StringComparer.Ordinal);

        lock (stateGate)
        {
          foreach (var packId in pendingSnapshot)
          {
            var liveState = packLookup.TryGetValue(packId, out var live) ? live.State : "not-installed";
            if (string.Equals(liveState, "installed", StringComparison.OrdinalIgnoreCase))
            {
              pendingPacks.Remove(packId);
              completedPacks.Add(packId);
              installedPendingRefresh.Add(packId);
            }
            else if (string.Equals(liveState, "installing", StringComparison.OrdinalIgnoreCase))
            {
              continue;
            }
            else
            {
              // Pack failed, was refused/needs-acceptance, or was cancelled by the user back to not-installed.
              pendingPacks.Remove(packId);
              failedPacksThisSession.Add(packId);
            }
          }
        }

        if (TakeReadyToRefresh())
        {
          await InvokeOnPacksInstalledAsync(cancellationToken).ConfigureAwait(false);
        }

        bool anyPendingLeft;
        lock (stateGate)
        {
          anyPendingLeft = pendingPacks.Count > 0;
        }

        if (!anyPendingLeft || Environment.TickCount64 - startedAt >= maxWait.TotalMilliseconds)
        {
          return;
        }
      }
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
    }
  }

  /// <summary>
  /// Returns true and drains ready packs when a country's batch has settled (no packs of that country remain
  /// installing) and at least one pack finished installing, or when all pending installs have finished.
  /// </summary>
  private bool TakeReadyToRefresh()
  {
    lock (stateGate)
    {
      if (installedPendingRefresh.Count == 0)
      {
        return false;
      }

      if (pendingPacks.Count == 0)
      {
        installedPendingRefresh.Clear();
        return true;
      }

      var ready = false;
      foreach (var spec in CountryGazetteers.All)
      {
        var anyInstallingForCountry = spec.PackIds.Any(pendingPacks.Contains);
        if (anyInstallingForCountry)
        {
          continue;
        }

        var anyFinishedForCountry = spec.PackIds.Any(installedPendingRefresh.Contains);
        if (anyFinishedForCountry)
        {
          foreach (var packId in spec.PackIds)
          {
            installedPendingRefresh.Remove(packId);
          }

          ready = true;
        }
      }

      return ready;
    }
  }

  private async Task InvokeOnPacksInstalledAsync(CancellationToken cancellationToken)
  {
    try
    {
      await onPacksInstalled(cancellationToken).ConfigureAwait(false);
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      Console.Error.WriteLine($"Geodata refresh after automatic gazetteer install failed: {ex.Message}");
    }
  }

  private async Task DefaultRefreshAsync(CancellationToken cancellationToken)
  {
    geodata.Refresh();
    await geodata.Namer.WaitAsync(cancellationToken).ConfigureAwait(false);
  }

  private static bool IsTerminalOrGated(string state) =>
      state.Equals("failed", StringComparison.OrdinalIgnoreCase)
      || state.Equals("error", StringComparison.OrdinalIgnoreCase)
      || state.Equals("broken", StringComparison.OrdinalIgnoreCase)
      || state.Equals("refused", StringComparison.OrdinalIgnoreCase)
      || state.Equals("needs-acceptance", StringComparison.OrdinalIgnoreCase);
}
