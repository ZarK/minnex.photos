namespace Minnex.Photos.Sidecar;

/// <summary>Where a place name of a photo came from (<c>item_places.name_sources</c>).</summary>
internal static class PlaceNameSource
{
  /// <summary>The names in the photo's own metadata: Apple Photos.</summary>
  public const string Apple = "apple";

  /// <summary>The names in the photo's file or its XMP sidecar.</summary>
  public const string File = "file";

  /// <summary>The app's own offline names.</summary>
  public const string App = "app";

  /// <summary>The words every view uses for a source.</summary>
  public static string Words(string source) => source switch
  {
    Apple => ApplePhotosRecords.Source,
    File => "The photo's file",
    _ => "Minnex Photos",
  };
}

/// <summary>The setting <c>places.names</c> as the naming reads it.</summary>
internal static class PlaceNamesOrder
{
  public const string Metadata = "metadata";
  public const string App = "app";

  public static bool MetadataFirst(string? order) => order != App;
}

/// <summary>
/// Joins the place names of a photo's metadata (<see cref="ApplePlaceNames"/>) with the names the app finds offline from the
/// photo's position, into one <see cref="PlaceNaming"/> in the one hierarchy of the places table: country, county or region,
/// town, local place. Per level the name of the source that comes first is used, and the other source fills a level the first has
/// no name for. A name both sources have is one place and keeps the id the app's datasets gave it. A name only the metadata has
/// becomes a place of its own under the place above it, with an id from its name; a place of the app's under another place than
/// the app's own gets an id under that place, so a place never has two parents.
/// </summary>
internal static class PlaceNameMerge
{
  /// <summary>The joined naming and the source of each of its names (a JSON object by level), or null when the metadata adds nothing.</summary>
  public static (PlaceNaming Naming, string Sources)? Merge(PlaceNaming? app, ApplePlaceNames apple, bool metadataFirst)
  {
    var known = app is { Unnamed: false } ? app : null;
    var metadataSource = apple.Source;
    PlaceEntity? Entity(string level) => known?.Entities.FirstOrDefault(entity => entity.Level == level);

    var sources = new Dictionary<string, string>(StringComparer.Ordinal);
    var entities = new List<PlaceEntity>();
    string? parentId = null;

    // Country: the same country code is the same country, named by the app's country list, so one country has one name.
    var appCountry = Entity(PlaceLevels.Country);
    var appleCountryName = apple.Country;
    string? countryName = null;
    string? countryCode = null;
    // Metadata names that name no country leave the app's country as it is; names of another country do not.
    var appleNamesACountry = apple.CountryCode is not null || appleCountryName is not null;
    if (appCountry is not null && (!appleNamesACountry || (apple.CountryCode is not null && apple.CountryCode == appCountry.CountryCode) || ApplePlaceNames.Same(appleCountryName, appCountry.Name) || !metadataFirst))
    {
      // The name shown is the app's, so the metadata is the source only when it spells the name the same.
      AddLevel(appCountry.Name, appCountry, metadataFirst && ApplePlaceNames.Same(appleCountryName, appCountry.Name) ? metadataSource : PlaceNameSource.App);
      countryName = appCountry.Name;
      countryCode = appCountry.CountryCode;
    }
    else if (appleCountryName is not null)
    {
      countryCode = apple.CountryCode;
      var id = countryCode is not null ? $"country:{countryCode}" : $"country-name:{appleCountryName}";
      var entity = new PlaceEntity(id, PlaceLevels.Country, appleCountryName, null, countryCode, null, null);
      AddLevel(appleCountryName, entity, metadataSource);
      countryName = appleCountryName;
    }
    else if (appCountry is not null)
    {
      AddLevel(appCountry.Name, appCountry, PlaceNameSource.App);
      countryName = appCountry.Name;
      countryCode = appCountry.CountryCode;
    }

    if (countryName is null)
    {
      // Without a country the names have no place in the hierarchy.
      return null;
    }

    void AddLevel(string name, PlaceEntity entity, string source)
    {
      var id = entity.Id;
      if (entity.Level != PlaceLevels.Country && entity.ParentId != parentId)
      {
        id = parentId is null ? entity.Id : $"{parentId}/{entity.Id}";
      }

      entities.Add(entity with { Id = id, Name = name, ParentId = entity.Level == PlaceLevels.Country ? null : parentId });
      parentId = id;
      sources[entity.Level] = source;
    }

    string? Level(string level, string? appleName, string idKind)
    {
      var appEntity = Entity(level);
      var appName = appEntity?.Name;
      string? name;
      string source;
      if (appleName is not null && (metadataFirst || appName is null))
      {
        (name, source) = (appleName, metadataSource);
      }
      else if (appName is not null)
      {
        (name, source) = (appName, PlaceNameSource.App);
      }
      else
      {
        return null;
      }

      PlaceEntity entity;
      if (appEntity is not null && (source == PlaceNameSource.App || ApplePlaceNames.Same(name, appEntity.Name)))
      {
        entity = appEntity;
        name = appEntity.Name;
      }
      else
      {
        var id = parentId is null ? $"{metadataSource}:{idKind}:{ApplePlaceNames.Normalized(name)}" : $"{parentId}/{metadataSource}:{idKind}:{ApplePlaceNames.Normalized(name)}";
        entity = new PlaceEntity(id, level, name, parentId, countryCode, null, null);
      }

      AddLevel(name, entity, source);
      return name;
    }

    var county = Level(PlaceLevels.County, apple.Region, "region");
    var town = Level(PlaceLevels.Town, apple.City, "city");

    // The local place: for a file, its own local place; for Apple Photos, a land spot else its district (never water
    // ahead of land); never the town's own name again. When the app found a specific outdoor spot, a generic Apple
    // district without an Apple land POI does not overwrite it.
    var appleLocal = apple.LocalName;
    if (appleLocal is not null && metadataSource == PlaceNameSource.Apple && apple.LandSpot is null && PlaceNamer.HasSpecificSpotLocal(known))
    {
      appleLocal = null;
    }

    if (ApplePlaceNames.Same(appleLocal, town))
    {
      appleLocal = null;
    }

    var local = Level(PlaceLevels.Local, appleLocal, "local");
    if (local is not null && ApplePlaceNames.Same(local, town))
    {
      // The app's own local place is the town's name: it adds no place.
      entities.RemoveAt(entities.Count - 1);
      sources.Remove(PlaceLevels.Local);
      local = null;
    }

    var name = PlaceNamer.NameOf(local, town, county);
    if (name is null)
    {
      return null;
    }

    // The address and the named feature: the first source's own, else the other's.
    string? address;
    if (metadataFirst)
    {
      address = apple.Address ?? known?.Address;
      sources["address"] = apple.Address is not null ? metadataSource : PlaceNameSource.App;
    }
    else
    {
      address = known?.Address ?? apple.Address;
      sources["address"] = known?.Address is not null ? PlaceNameSource.App : metadataSource;
    }

    if (address is null)
    {
      sources.Remove("address");
    }

    var appleLandFeature = apple.LandSpot is { } landSpot
        ? new PlaceFeature(landSpot.Name, landSpot.Kind, $"{metadataSource}:{ApplePlaceNames.Normalized(landSpot.Name)}")
        : null;
    var appleWaterFeature = apple.WaterSpot is { } waterSpot
        ? new PlaceFeature(waterSpot.Name, waterSpot.Kind, $"{metadataSource}:{ApplePlaceNames.Normalized(waterSpot.Name)}")
        : null;
    PlaceFeature? feature;
    if (metadataFirst)
    {
      if (appleLandFeature is not null)
      {
        feature = metadataSource == PlaceNameSource.File && known?.Feature is { } appFeature && ApplePlaceNames.Same(appFeature.Name, appleLandFeature.Name)
            ? appFeature
            : appleLandFeature;
        sources["feature"] = metadataSource;
      }
      else if (known?.Feature is not null)
      {
        feature = known.Feature;
        sources["feature"] = PlaceNameSource.App;
      }
      else if (appleWaterFeature is not null)
      {
        feature = appleWaterFeature;
        sources["feature"] = metadataSource;
      }
      else
      {
        feature = null;
      }
    }
    else
    {
      feature = known?.Feature ?? appleLandFeature ?? appleWaterFeature;
      if (feature is not null)
      {
        sources["feature"] = known?.Feature is not null ? PlaceNameSource.App : metadataSource;
      }
    }

    var how = sources.GetValueOrDefault(PlaceLevels.Local) switch
    {
      PlaceNameSource.Apple => "apple photos",
      PlaceNameSource.File => "file",
      _ => known?.PlaceHow,
    };
    var naming = new PlaceNaming(
        entities[^1].Id,
        name,
        local,
        town,
        county,
        countryName,
        countryCode,
        address,
        feature,
        how,
        false,
        entities);
    return (naming, Json(sources));
  }

  /// <summary>The sources of the names as a JSON object, levels in the order of the hierarchy.</summary>
  private static string Json(IReadOnlyDictionary<string, string> sources) =>
      "{" + string.Join(",", new[] { PlaceLevels.Country, PlaceLevels.County, PlaceLevels.Town, PlaceLevels.Local, "address", "feature" }
          .Where(sources.ContainsKey)
          .Select(key => $"\"{key}\":\"{sources[key]}\"")) + "}";
}
