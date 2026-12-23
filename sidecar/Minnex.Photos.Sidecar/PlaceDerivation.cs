using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>A row of <c>places</c>: a place of the hierarchy or a user place.</summary>
internal sealed record PlaceRecordRow(
    string Id,
    string Level,
    string Kind,
    string Label,
    string Name,
    string? ParentId,
    string? Local,
    string? Town,
    string? County,
    string Country,
    string? CountryCode,
    double? Latitude,
    double? Longitude)
{
  /// <summary>The rows of a naming: its entities, from the country down to the finest, which carries the naming's full name.</summary>
  public static IEnumerable<PlaceRecordRow> FromNaming(PlaceNaming naming)
  {
    foreach (var entity in naming.Entities)
    {
      if (entity.Level == PlaceLevels.UnnamedArea)
      {
        yield return new PlaceRecordRow(entity.Id, PlaceLevels.UnnamedArea, "unnamed_area", entity.Name, entity.Name, null, null, null, null, PlaceNamer.UnnamedCountry, null, entity.Lat, entity.Lon);
        continue;
      }

      var finest = entity.Id == naming.PlaceId;
      var (local, town, county) = entity.Level switch
      {
        PlaceLevels.Country => ((string?)null, (string?)null, (string?)null),
        PlaceLevels.County => (null, null, entity.Name),
        PlaceLevels.Town => (null, entity.Name, naming.County),
        _ => (entity.Name, naming.Town, naming.County),
      };
      var name = finest ? naming.Name : entity.Level == PlaceLevels.Local ? PlaceNamer.NameOf(local, town, county) ?? entity.Name : entity.Name;
      yield return new PlaceRecordRow(entity.Id, entity.Level, "named", entity.Name, name, entity.ParentId, local, town, county, naming.Country, naming.CountryCode ?? entity.CountryCode, entity.Lat, entity.Lon);
    }
  }

  /// <summary>
  /// The row of a user place, under the town (else the county or country) that naming finds at its
  /// pin: "Name, Town", with the record's own town when it has one.
  /// </summary>
  public static PlaceRecordRow FromUserPlace(UserPlaceRecord place, PlaceNaming? naming)
  {
    var parent = naming?.Entities.LastOrDefault(entity => entity.Level is PlaceLevels.Town or PlaceLevels.County or PlaceLevels.Country);
    var town = place.Town ?? naming?.Town;
    var name = town is not null && !ContainsTown(place.Name, town) ? $"{place.Name}, {town}" : place.Name;
    var kind = place.Kind switch
    {
      "area" => "area",
      "spot" => "spot",
      _ => "venue",
    };
    var named = naming is { Unnamed: false };
    return new PlaceRecordRow(
        place.Id,
        "user_place",
        kind,
        place.Name,
        name,
        parent?.Id,
        null,
        town,
        named ? naming!.County : null,
        named ? naming!.Country : place.Country ?? PlaceNamer.UnnamedCountry,
        named ? naming!.CountryCode : null,
        place.Latitude,
        place.Longitude);
  }

  /// <summary>Whether <paramref name="placeName"/> already contains <paramref name="town"/> as a whole word or segment (case-insensitive).</summary>
  internal static bool ContainsTown(string placeName, string town)
  {
    if (string.IsNullOrWhiteSpace(placeName) || string.IsNullOrWhiteSpace(town))
    {
      return false;
    }

    var needle = town.Trim();
    var start = 0;
    while (start <= placeName.Length - needle.Length)
    {
      var index = placeName.IndexOf(needle, start, StringComparison.OrdinalIgnoreCase);
      if (index < 0)
      {
        return false;
      }

      var leftOk = index == 0 || !char.IsLetterOrDigit(placeName[index - 1]);
      var end = index + needle.Length;
      var rightOk = end == placeName.Length || !char.IsLetterOrDigit(placeName[end]);
      if (leftOk && rightOk)
      {
        return true;
      }

      start = index + 1;
    }

    return false;
  }
}

/// <summary>The place of one minnex item as the stages derive it (<c>item_places</c>).</summary>
internal sealed record ItemPlaceRow(
    string MinnexItemId,
    EffectiveLocation Location,
    string? PlaceId,
    string? Address,
    PlaceFeature? Feature,
    string? PlaceHow,
    string Inputs,
    string? DataVersion,
    string DerivedBy,
    string? NameSources = null);

/// <summary>
/// What a stage writes for one minnex item: its place row (null when it has no location), the place
/// records the row names, the homes and workplace places it was taken at, and whether the stored
/// row already holds this answer, so it is kept as it is.
/// </summary>
internal sealed record ItemPlaceDerivation(
    string MinnexItemId,
    ItemPlaceRow? Row,
    IReadOnlyList<PlaceRecordRow> Records,
    IReadOnlyList<AtPlace> AtPlaces,
    bool RowIsCurrent);

/// <summary>
/// Derives the place of a minnex item from its effective location. An own position (the user's
/// place, a route position the user set, GPS) takes the user place whose radius holds it, else it is
/// named by the offline geocoder; a place the user chose keeps its place and its address. An
/// inferred place takes the name of the GPS photos it came from and is never geocoded; a place
/// inferred from a workout route has no name. The homes and workplace places follow from the
/// location and the month.
/// </summary>
internal static class PlaceDerivation
{
  public const string NamePlaces = "name_places";
  public const string PlaceInTime = "place_in_time";

  public static ItemPlaceDerivation Derive(
      PlaceItemInputs inputs,
      PlaceRecords records,
      Func<double, double, PlaceNaming?>? name,
      string? dataVersion,
      string derivedBy)
  {
    var location = inputs.Location;
    var atPlaces = records.AtPlaces(location, inputs.Month);
    if (location is null)
    {
      return new ItemPlaceDerivation(inputs.MinnexItemId, null, [], atPlaces, inputs.StoredInputs is null);
    }

    if (!location.OwnPosition)
    {
      var inferred = inputs.Inferred!;
      var inferredRow = new ItemPlaceRow(inputs.MinnexItemId, location, inferred.PlaceId, null, null, null, Signature(location, inferred.PlaceId, null, null), null, derivedBy);
      return new ItemPlaceDerivation(inputs.MinnexItemId, inferredRow, [], atPlaces, inputs.StoredInputs == inferredRow.Inputs);
    }

    var chosen = inputs.UserPlace is { } given
        ? given.UserPlaceId is { } chosenUserPlace ? records.FindUserPlace(chosenUserPlace) : null
        : null;
    var explicitPlaceId = inputs.UserPlace?.UserPlaceId is null ? inputs.UserPlace?.PlaceId : null;
    var area = chosen is null && explicitPlaceId is null ? records.UserPlaceAt(location) : null;
    var userPlace = chosen ?? area;
    var inputsText = Signature(location, explicitPlaceId ?? userPlace?.Id, inputs.UserPlace?.Address, userPlace);

    // The names in the photo's own metadata name the place its own position gives, unless the user chose a place for it; they
    // never give the position.
    var apple = explicitPlaceId is null && userPlace is null ? inputs.Apple : null;
    var metadataFirst = PlaceNamesOrder.MetadataFirst(inputs.NamesOrder);
    if (apple is not null)
    {
      inputsText += $"|names:{(metadataFirst ? PlaceNamesOrder.Metadata : PlaceNamesOrder.App)}|{apple.Signature}";
    }

    // A place the user gave keeps its own address and has no feature; it needs the geocoder only
    // to be named when the user chose no place.
    var geocodeItem = location.Source != PlaceSources.User || (explicitPlaceId is null && userPlace is null);
    if (inputs.StoredInputs == inputsText && (!geocodeItem || inputs.StoredDataVersion == dataVersion))
    {
      return new ItemPlaceDerivation(inputs.MinnexItemId, null, [], atPlaces, true);
    }

    var rows = new List<PlaceRecordRow>();
    PlaceNaming? naming = geocodeItem ? name?.Invoke(location.Position.Latitude, location.Position.Longitude) : null;
    if (naming is not null)
    {
      rows.AddRange(PlaceRecordRow.FromNaming(naming));
    }
    else if (explicitPlaceId is not null
        && name?.Invoke(location.Position.Latitude, location.Position.Longitude) is { } chosenNaming
        && chosenNaming.Entities.Any(entity => entity.Id == explicitPlaceId))
    {
      // A place the user picked by its id is named at its position only for its record and the
      // places above it, which no photo may have named yet.
      rows.AddRange(PlaceRecordRow.FromNaming(chosenNaming));
    }

    if (userPlace is not null)
    {
      var placeNaming = name?.Invoke(userPlace.Latitude, userPlace.Longitude);
      if (placeNaming is not null)
      {
        rows.AddRange(PlaceRecordRow.FromNaming(placeNaming).Where(row => row.Level is not (PlaceLevels.Local or PlaceLevels.UnnamedArea)));
      }

      rows.Add(PlaceRecordRow.FromUserPlace(userPlace, placeNaming));
    }

    string? nameSources = null;
    if (apple is not null && geocodeItem && PlaceNameMerge.Merge(naming, apple, metadataFirst) is { } merged)
    {
      naming = merged.Naming;
      nameSources = merged.Sources;
      rows.Clear();
      rows.AddRange(PlaceRecordRow.FromNaming(naming));
    }

    var placeId = explicitPlaceId ?? userPlace?.Id ?? naming?.PlaceId;
    var address = location.Source == PlaceSources.User ? inputs.UserPlace!.Address : naming?.Address;
    var feature = location.Source == PlaceSources.User ? null : naming?.Feature;
    var row = new ItemPlaceRow(
        inputs.MinnexItemId,
        location,
        placeId,
        address,
        feature,
        naming?.PlaceHow,
        inputsText,
        geocodeItem ? dataVersion : null,
        derivedBy,
        nameSources);
    return new ItemPlaceDerivation(inputs.MinnexItemId, row, rows, atPlaces, false);
  }

  /// <summary>What a place row is derived from: the location and its source, the place chosen for it and the user place that holds it.</summary>
  internal static string Signature(EffectiveLocation location, string? placeId, string? address, UserPlaceRecord? userPlace)
  {
    var builder = new StringBuilder();
    builder.Append(location.Source).Append('|')
        .Append(location.Position.Latitude.ToString("R", CultureInfo.InvariantCulture)).Append('|')
        .Append(location.Position.Longitude.ToString("R", CultureInfo.InvariantCulture)).Append('|')
        .Append(location.ContextOnly ? '1' : '0').Append('|')
        .Append(placeId).Append('|')
        .Append(address);
    if (userPlace is not null)
    {
      builder.Append('|').Append(userPlace.Name).Append('|').Append(userPlace.Town).Append('|')
          .Append(userPlace.Latitude.ToString("R", CultureInfo.InvariantCulture)).Append('|')
          .Append(userPlace.Longitude.ToString("R", CultureInfo.InvariantCulture));
    }

    return builder.ToString();
  }

  /// <summary>
  /// The minnex items whose place was named from other geodata or by other naming rules than those of now, which are
  /// named again in the background, told apart by why: named from the geodata of now by earlier naming rules, or
  /// named from other geodata (the offline maps or a place register changed).
  /// </summary>
  public static (IReadOnlyList<string> ByEarlierRules, IReadOnlyList<string> FromOtherGeodata) NamedByOtherVersions(SqliteConnection connection, GeodataService geodata)
  {
    var now = GeodataVersions.Of(geodata);
    var earlier = Enumerable.Range(1, PlaceNamer.RulesVersion - 1).Select(rules => GeodataVersions.Of(geodata, rules)).ToArray();
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT minnex_item_id, data_version, latitude, longitude FROM item_places WHERE data_version IS NOT NULL ORDER BY minnex_item_id;";
    using var reader = command.ExecuteReader();
    var byRules = new List<string>();
    var fromGeodata = new List<string>();
    while (reader.Read())
    {
      var (stored, lat, lon) = (reader.GetString(1), reader.GetDouble(2), reader.GetDouble(3));
      if (stored == now.At(lat, lon))
      {
        continue;
      }

      (earlier.Any(versions => versions.At(lat, lon) == stored) ? byRules : fromGeodata).Add(reader.GetString(0));
    }

    return (byRules, fromGeodata);
  }

  /// <summary>
  /// A short version of the naming rules and of the geodata a naming came from: the source files of the loaded datasets
  /// and the map archives of the packs, so naming runs again when any of them changes. A position in an area of the
  /// detailed map the engine downloaded has a version of its own (<see cref="GeodataVersions"/>).
  /// </summary>
  /// <param name="rules">The version of the naming rules; those of now unless told.</param>
  public static string GeodataVersion(GeodataService geodata, int rules = PlaceNamer.RulesVersion) => Version(rules, GeodataSources(geodata));

  /// <summary>The version of a naming from <paramref name="sources"/> by the rules of version <paramref name="rules"/>.</summary>
  internal static string Version(int rules, IEnumerable<string> sources)
  {
    var parts = sources.Prepend(string.Create(CultureInfo.InvariantCulture, $"rules={rules}"));
    var hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts)));
    return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
  }

  internal static IReadOnlyList<string> GeodataSources(GeodataService geodata)
  {
    var sources = new List<string>();
    foreach (var report in geodata.Reports().Where(report => report.State == "loaded" && report.Source is not null))
    {
      sources.Add(report.Dataset + "=" + (File.Exists(report.Source) ? GeodataIndexFile.SourceSignature([report.Source!]) : report.Source));
    }

    // The detailed map the engine downloaded names only the positions in its areas, and gives them their own version.
    foreach (var archive in geodata.Archives().Where(archive => !archive.Detail))
    {
      sources.Add(string.Create(CultureInfo.InvariantCulture, $"map={archive.Name}|{archive.Bytes}"));
    }

    return sources;
  }
}

/// <summary>The places named from other geodata or by other naming rules than those of now are named again in the background.</summary>
internal static class PlacesNamedAgain
{
  public static void Request(string databasePath, GeodataService geodata, EngineDerivationRequests derivations)
  {
    try
    {
      using var connection = PipelineSqlite.OpenRead(databasePath);
      var (byRules, fromGeodata) = PlaceDerivation.NamedByOtherVersions(connection, geodata);
      if (byRules.Count > 0)
      {
        derivations.Request(EngineDerivationRequests.PlaceNames, byRules, EngineReason.ForRules(EngineDerivationRequests.PlaceNames, "place_naming", PlaceNamer.RulesVersion));
      }

      if (fromGeodata.Count > 0)
      {
        derivations.Request(EngineDerivationRequests.PlaceNames, fromGeodata, EngineReason.ForLibrary(EngineReason.MapDataTopic));
      }
    }
    catch (SqliteException ex)
    {
      Console.Error.WriteLine($"The place names check could not read the library: {ex.Message}");
    }
  }

  /// <summary>
  /// The minnex items of a request of this check that still need it when its job is made: those whose place is still
  /// named from other geodata or by other naming rules. A request waits while a job names its photos, and the check
  /// asks again at every start and after each map download for the photos that job has not come to; once the job named
  /// them they are not named again. Requests of other derivations or reasons, and every request while the geodata is
  /// not loaded, keep all their items.
  /// </summary>
  public static IReadOnlyList<string> StillNeeded(string databasePath, GeodataService geodata, string derivation, EngineReason reason, IReadOnlyList<string> minnexItemIds)
  {
    ArgumentNullException.ThrowIfNull(geodata);
    ArgumentNullException.ThrowIfNull(reason);
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    var ofThisCheck = derivation == EngineDerivationRequests.PlaceNames
        && ((reason.Kind == EngineReason.LibraryKind && reason.Topic == EngineReason.MapDataTopic)
            || (reason.Kind == EngineReason.RulesKind && reason.Topic == EngineDerivationRequests.PlaceNames));
    if (!ofThisCheck || !geodata.Namer.IsCompletedSuccessfully || !geodata.KnowsItsData)
    {
      return minnexItemIds;
    }

    using var connection = PipelineSqlite.OpenRead(databasePath);
    var (byRules, fromGeodata) = PlaceDerivation.NamedByOtherVersions(connection, geodata);
    var stale = new HashSet<string>(byRules, StringComparer.Ordinal);
    stale.UnionWith(fromGeodata);
    return minnexItemIds.Where(stale.Contains).ToArray();
  }
}

/// <summary>
/// The versions of the geodata a naming comes from: <see cref="Standard"/> where the map packs name a position, and for a
/// position in an area of the detailed map the engine downloaded, the same with the build of the world map the area came
/// from. A download names again only the photos in its new areas.
/// </summary>
internal sealed class GeodataVersions
{
  private readonly IReadOnlyDictionary<MapCell, string> areas;
  private readonly Dictionary<string, string> byBuild = new(StringComparer.Ordinal);

  private GeodataVersions(string standard, IReadOnlyDictionary<MapCell, string> areas, Func<string, string> versionOfBuild)
  {
    Standard = standard;
    this.areas = areas;
    foreach (var build in areas.Values.Distinct(StringComparer.Ordinal))
    {
      byBuild[build] = versionOfBuild(build);
    }
  }

  public string Standard { get; }

  public static GeodataVersions Of(GeodataService geodata, int rules = PlaceNamer.RulesVersion)
  {
    ArgumentNullException.ThrowIfNull(geodata);
    var sources = PlaceDerivation.GeodataSources(geodata);
    return new GeodataVersions(
        PlaceDerivation.Version(rules, sources),
        geodata.DetailAreas.Builds,
        build => PlaceDerivation.Version(rules, sources.Append(string.Create(CultureInfo.InvariantCulture, $"detail={build}"))));
  }

  /// <summary>The version of a naming of the position.</summary>
  public string At(double lat, double lon) => areas.TryGetValue(MapCell.Of(lat, lon), out var build) ? byBuild[build] : Standard;
}

/// <summary>Writes the place tables inside the engine write transaction. Every write is idempotent.</summary>
internal static class PlaceStore
{
  public const int NamePlacesVersion = 1;
  public const int PlaceInTimeVersion = 1;

  /// <summary>Adds or changes place records; a record whose values are the same is left as it is.</summary>
  public static void UpsertRecords(SqliteCommand command, IEnumerable<PlaceRecordRow> rows, string now)
  {
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO places (id, level, kind, label, name, parent_id, local, town, county, country, country_code, latitude, longitude, updated_at)
        VALUES ($id, $level, $kind, $label, $name, $parent, $local, $town, $county, $country, $code, $lat, $lon, $now)
        ON CONFLICT(id) DO UPDATE SET
            level = excluded.level, kind = excluded.kind, label = excluded.label, name = excluded.name, parent_id = excluded.parent_id,
            local = excluded.local, town = excluded.town, county = excluded.county, country = excluded.country,
            country_code = excluded.country_code, latitude = excluded.latitude, longitude = excluded.longitude, updated_at = excluded.updated_at
        WHERE (places.level, places.kind, places.label, places.name, places.parent_id, places.local, places.town, places.county, places.country, places.country_code, places.latitude, places.longitude)
            IS NOT (excluded.level, excluded.kind, excluded.label, excluded.name, excluded.parent_id, excluded.local, excluded.town, excluded.county, excluded.country, excluded.country_code, excluded.latitude, excluded.longitude);
        """;
    var id = command.Parameters.Add("$id", SqliteType.Text);
    var level = command.Parameters.Add("$level", SqliteType.Text);
    var kind = command.Parameters.Add("$kind", SqliteType.Text);
    var label = command.Parameters.Add("$label", SqliteType.Text);
    var name = command.Parameters.Add("$name", SqliteType.Text);
    var parent = command.Parameters.Add("$parent", SqliteType.Text);
    var local = command.Parameters.Add("$local", SqliteType.Text);
    var town = command.Parameters.Add("$town", SqliteType.Text);
    var county = command.Parameters.Add("$county", SqliteType.Text);
    var country = command.Parameters.Add("$country", SqliteType.Text);
    var code = command.Parameters.Add("$code", SqliteType.Text);
    var lat = command.Parameters.Add("$lat", SqliteType.Real);
    var lon = command.Parameters.Add("$lon", SqliteType.Real);
    command.Parameters.AddWithValue("$now", now);
    foreach (var row in rows)
    {
      id.Value = row.Id;
      level.Value = row.Level;
      kind.Value = row.Kind;
      label.Value = row.Label;
      name.Value = row.Name;
      parent.Value = Db(row.ParentId);
      local.Value = Db(row.Local);
      town.Value = Db(row.Town);
      county.Value = Db(row.County);
      country.Value = row.Country;
      code.Value = Db(row.CountryCode);
      lat.Value = row.Latitude is { } latitude ? latitude : DBNull.Value;
      lon.Value = row.Longitude is { } longitude ? longitude : DBNull.Value;
      command.ExecuteNonQuery();
    }

    command.Parameters.Clear();
  }

  /// <summary>Writes the place row of a minnex item. Returns whether it changed what the library shows.</summary>
  public static bool WriteItemPlace(SqliteCommand command, ItemPlaceRow row, string now)
  {
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO item_places (minnex_item_id, latitude, longitude, place_source, own_position, context_only, place_id, address,
                                 feature_name, feature_kind, feature_source_id, place_how, name_sources, inputs, data_version, stage_version, derived_by, derived_at)
        VALUES ($id, $lat, $lon, $source, $own, $context, $place, $address, $featureName, $featureKind, $featureId, $how, $sources, $inputs, $data, $version, $by, $now)
        ON CONFLICT(minnex_item_id) DO UPDATE SET
            latitude = excluded.latitude, longitude = excluded.longitude, place_source = excluded.place_source, own_position = excluded.own_position,
            context_only = excluded.context_only, place_id = excluded.place_id, address = excluded.address, feature_name = excluded.feature_name,
            feature_kind = excluded.feature_kind, feature_source_id = excluded.feature_source_id, place_how = excluded.place_how, name_sources = excluded.name_sources,
            inputs = excluded.inputs, data_version = excluded.data_version, stage_version = excluded.stage_version,
            derived_by = excluded.derived_by, derived_at = excluded.derived_at
        WHERE (item_places.latitude, item_places.longitude, item_places.place_source, item_places.context_only, item_places.place_id,
               item_places.address, item_places.feature_name, item_places.feature_kind, item_places.place_how, item_places.name_sources, item_places.inputs, item_places.data_version)
            IS NOT (excluded.latitude, excluded.longitude, excluded.place_source, excluded.context_only, excluded.place_id,
               excluded.address, excluded.feature_name, excluded.feature_kind, excluded.place_how, excluded.name_sources, excluded.inputs, excluded.data_version);
        """;
    command.Parameters.AddWithValue("$id", row.MinnexItemId);
    command.Parameters.AddWithValue("$lat", row.Location.Position.Latitude);
    command.Parameters.AddWithValue("$lon", row.Location.Position.Longitude);
    command.Parameters.AddWithValue("$source", row.Location.Source);
    command.Parameters.AddWithValue("$own", row.Location.OwnPosition ? 1 : 0);
    command.Parameters.AddWithValue("$context", row.Location.ContextOnly ? 1 : 0);
    command.Parameters.AddWithValue("$place", Db(row.PlaceId));
    command.Parameters.AddWithValue("$address", Db(row.Address));
    command.Parameters.AddWithValue("$featureName", Db(row.Feature?.Name));
    command.Parameters.AddWithValue("$featureKind", Db(row.Feature?.Kind));
    command.Parameters.AddWithValue("$featureId", Db(row.Feature?.SourceId));
    command.Parameters.AddWithValue("$how", Db(row.PlaceHow));
    command.Parameters.AddWithValue("$sources", Db(row.NameSources));
    command.Parameters.AddWithValue("$inputs", row.Inputs);
    command.Parameters.AddWithValue("$data", Db(row.DataVersion));
    command.Parameters.AddWithValue("$version", row.DerivedBy == PlaceDerivation.NamePlaces ? NamePlacesVersion : PlaceInTimeVersion);
    command.Parameters.AddWithValue("$by", row.DerivedBy);
    command.Parameters.AddWithValue("$now", now);
    var changed = command.ExecuteNonQuery() > 0;
    command.Parameters.Clear();
    return changed;
  }

  /// <summary>Removes the place row of a minnex item that has no location any more. Returns whether there was one.</summary>
  public static bool DeleteItemPlace(SqliteCommand command, string minnexItemId)
  {
    command.Parameters.Clear();
    command.CommandText = "DELETE FROM item_places WHERE minnex_item_id = $id;";
    command.Parameters.AddWithValue("$id", minnexItemId);
    var changed = command.ExecuteNonQuery() > 0;
    command.Parameters.Clear();
    return changed;
  }

  /// <summary>Replaces the homes and workplace places of a minnex item. Returns whether they changed.</summary>
  public static bool ReplaceAtPlaces(SqliteCommand command, string minnexItemId, IReadOnlyList<AtPlace> atPlaces)
  {
    command.Parameters.Clear();
    command.Parameters.AddWithValue("$id", minnexItemId);
    if (atPlaces.Count == 0)
    {
      // Most items are at no place: one statement says whether they were.
      command.CommandText = "DELETE FROM item_at_places WHERE minnex_item_id = $id;";
      var removed = command.ExecuteNonQuery() > 0;
      command.Parameters.Clear();
      return removed;
    }

    command.CommandText = "SELECT target_kind, target_id, inferred FROM item_at_places WHERE minnex_item_id = $id ORDER BY seq;";
    var before = new List<AtPlace>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        before.Add(new AtPlace(reader.GetString(0), reader.GetString(1), reader.GetInt64(2) == 1));
      }
    }

    if (before.SequenceEqual(atPlaces))
    {
      command.Parameters.Clear();
      return false;
    }

    command.CommandText = "DELETE FROM item_at_places WHERE minnex_item_id = $id;";
    command.ExecuteNonQuery();
    command.CommandText = "INSERT INTO item_at_places (minnex_item_id, seq, target_kind, target_id, inferred) VALUES ($id, $seq, $kind, $target, $inferred);";
    var seq = command.Parameters.Add("$seq", SqliteType.Integer);
    var kind = command.Parameters.Add("$kind", SqliteType.Text);
    var target = command.Parameters.Add("$target", SqliteType.Text);
    var inferred = command.Parameters.Add("$inferred", SqliteType.Integer);
    for (var index = 0; index < atPlaces.Count; index++)
    {
      seq.Value = index;
      kind.Value = atPlaces[index].TargetKind;
      target.Value = atPlaces[index].TargetId;
      inferred.Value = atPlaces[index].Inferred ? 1 : 0;
      command.ExecuteNonQuery();
    }

    command.Parameters.Clear();
    return true;
  }

  /// <summary>
  /// Writes the place row and whose place of one minnex item; the caller writes the place records
  /// the derivation names. Returns whether the item's place or whose place changed.
  /// </summary>
  public static bool Apply(SqliteCommand command, ItemPlaceDerivation derivation, string now)
  {
    var changed = false;
    if (derivation.Row is { } row)
    {
      changed |= WriteItemPlace(command, row, now);
    }
    else if (!derivation.RowIsCurrent)
    {
      changed |= DeleteItemPlace(command, derivation.MinnexItemId);
    }

    changed |= ReplaceAtPlaces(command, derivation.MinnexItemId, derivation.AtPlaces);
    return changed;
  }

  private static object Db(string? value) => value is null ? DBNull.Value : value;
}
