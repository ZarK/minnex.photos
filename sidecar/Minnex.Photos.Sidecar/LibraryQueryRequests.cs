// The view query as the library routes receive it (engine contract 3.4): selections per dimension,
// the scope, a search, a colour match, stacks, the grouping, the sort and whether veiled minnex items
// may show; with the counts to compute and the surface that asks, so a newer query of the same
// surface cancels the older one.

using System.Text.Json;

namespace Minnex.Photos.Sidecar;

/// <summary>A request that does not describe a valid query; answered with VALIDATION_ERROR and the field.</summary>
internal sealed class LibraryQueryValidationException : Exception
{
  public LibraryQueryValidationException(string field, string message)
      : base(message)
  {
    Field = field;
  }

  public string Field { get; }
}

/// <summary>The kinds of search a view query can carry.</summary>
internal static class LibrarySearchKinds
{
  public const string Photos = "photos";
  public const string Like = "like";
  public const string TextInPhotos = "textInPhotos";
  public const string Color = "color";
}

/// <summary>A search of the view query: picture words, "looks like" a minnex item, text in photos, or a colour.</summary>
/// <param name="Text">The words of a picture or text search.</param>
/// <param name="MinnexItemId">The minnex item a "looks like" search starts from.</param>
/// <param name="Lab">The CIE Lab colour of a colour match.</param>
internal sealed record LibrarySearchRequest(string Kind, string? Text, string? MinnexItemId, (double L, double A, double B)? Lab);

/// <summary>What narrows the library before any filter.</summary>
/// <param name="WorkId">The background work whose photos are the scope (<see cref="EngineWork"/>).</param>
/// <param name="NameRegionsWithoutFace">When true, narrows to active items with an unmatched person or pet name region.</param>
internal sealed record LibraryScopeRequest(
    string? PersonId,
    string? AlbumId,
    string? ActivityId,
    string? TripId,
    IReadOnlyList<string>? MinnexItemIds,
    IReadOnlyList<int>? Ordinals,
    LibraryMapBox? MapBox = null,
    string? WorkId = null,
    bool NameRegionsWithoutFace = false,
    string? LifeStage = null,
    string? PlaceId = null)
{
  public static LibraryScopeRequest Library { get; } = new(null, null, null, null, null, null);
}

/// <summary>A box on the map as a scope: the minnex items placed inside it, with or without the ones placed from the photos around them.</summary>
internal sealed record LibraryMapBox(double South, double West, double North, double East, bool Inferred);

/// <summary>A distance filter relative to one selected photo: required picture distance, plus optional capture time and position limits.</summary>
internal sealed record LibraryDistanceRequest(string MinnexItemId, double? Picture, long? TimeSeconds, double? PositionMetres);

/// <summary>The view query of a library surface.</summary>
internal sealed record LibraryQueryRequest(
    IReadOnlyDictionary<string, FacetSelection> Selections,
    LibraryScopeRequest Scope,
    LibrarySearchRequest? Search,
    LibrarySearchRequest? ColorMatch,
    StackLevel Stacks,
    string GroupBy,
    string Sort,
    bool IncludeOutOfSight,
    IReadOnlyList<FacetCountRequest> Counts,
    string Surface,
    LibraryDistanceRequest? Distance = null,
    string? Direction = null)
{
  public static LibraryQueryRequest Library { get; } = new(
      new Dictionary<string, FacetSelection>(StringComparer.Ordinal),
      LibraryScopeRequest.Library,
      null,
      null,
      StackLevel.Bursts,
      "date",
      "new",
      false,
      Array.Empty<FacetCountRequest>(),
      "default");

  public static IReadOnlyList<string> GroupBys { get; } = new[] { "date", "place", "person", "event", "folder", "source", "match", "none" };

  public static IReadOnlyList<string> FileSorts { get; } = new[]
  {
    "fileSize", "pixelSize", "fileType", "videoLength", "camera", "fileDate", "fileCopies", "folderPath",
    "fileName", "dateAdded", "aspectRatio",
  };

  public static IReadOnlyList<string> Sorts { get; } = new[] { "new", "old", "count", "name" }.Concat(FileSorts).ToArray();

  public static IReadOnlyList<string> Directions { get; } = new[] { "asc", "desc" };

  public const string FileSortRequiresNoGroupingMessage = "A file sort orders the photos without a grouping: groupBy must be none.";

  public static string NoGroupingRequiresFileSortMessage { get; } =
      $"Without a grouping the sort is a file sort: one of {string.Join(", ", FileSorts)}.";

  public static bool IsFileSort(string? sort) => sort is not null && FileSorts.Contains(sort, StringComparer.Ordinal);

  /// <summary>
  /// The dimensions whose default exclusions do not apply (<see cref="LibraryQuery.LiftedDefaults"/>); empty by default.
  /// No body sets it: <see cref="Parse"/> never reads it.
  /// </summary>
  public IReadOnlySet<string> LiftedDefaults { get; init; } = new HashSet<string>(StringComparer.Ordinal);

  /// <summary>
  /// Reads a view query. <paramref name="prefix"/> names where it sits in the body, for the field
  /// of a validation error ("query" when the query is nested, empty when it is the body).
  /// </summary>
  public static LibraryQueryRequest Parse(JsonElement element, string prefix = "")
  {
    if (element.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
    {
      return Library;
    }

    if (element.ValueKind != JsonValueKind.Object)
    {
      throw new LibraryQueryValidationException(Field(prefix, null), "The query must be a JSON object.");
    }

    var selections = new Dictionary<string, FacetSelection>(StringComparer.Ordinal);
    if (element.TryGetProperty("selections", out var selectionsElement) && selectionsElement.ValueKind != JsonValueKind.Null)
    {
      if (selectionsElement.ValueKind != JsonValueKind.Object)
      {
        throw new LibraryQueryValidationException(Field(prefix, "selections"), "selections must be an object of dimensions.");
      }

      foreach (var dimension in selectionsElement.EnumerateObject())
      {
        var field = Field(prefix, $"selections.{dimension.Name}");
        if (dimension.Value.ValueKind != JsonValueKind.Object)
        {
          throw new LibraryQueryValidationException(field, "A dimension's selection is { selected, excluded }.");
        }

        selections[dimension.Name] = FacetSelection.Of(Ids(dimension.Value, "selected", field), Ids(dimension.Value, "excluded", field));
      }
    }

    var scope = LibraryScopeRequest.Library;
    if (element.TryGetProperty("scope", out var scopeElement) && scopeElement.ValueKind != JsonValueKind.Null)
    {
      if (scopeElement.ValueKind != JsonValueKind.Object)
      {
        throw new LibraryQueryValidationException(Field(prefix, "scope"), "scope must be an object.");
      }

      var lifeStage = Text(scopeElement, "lifeStage", Field(prefix, "scope.lifeStage"));
      if (lifeStage is not null && !FaceLifeStages.IsValid(lifeStage))
      {
        throw new LibraryQueryValidationException(
            Field(prefix, "scope.lifeStage"),
            $"Life stage must be one of {string.Join(", ", FaceLifeStages.Ordered.Select(stage => stage.Key))}.");
      }

      scope = new LibraryScopeRequest(
          Text(scopeElement, "personId", Field(prefix, "scope.personId")),
          Text(scopeElement, "albumId", Field(prefix, "scope.albumId")),
          Text(scopeElement, "activityId", Field(prefix, "scope.activityId")),
          Text(scopeElement, "tripId", Field(prefix, "scope.tripId")),
          scopeElement.TryGetProperty("minnexItemIds", out var ids) && ids.ValueKind != JsonValueKind.Null ? Strings(ids, Field(prefix, "scope.minnexItemIds")) : null,
          scopeElement.TryGetProperty("ordinals", out var ordinals) && ordinals.ValueKind != JsonValueKind.Null ? Integers(ordinals, Field(prefix, "scope.ordinals")) : null,
          scopeElement.TryGetProperty("bbox", out var box) && box.ValueKind != JsonValueKind.Null ? MapBox(box, Field(prefix, "scope.bbox")) : null,
          Text(scopeElement, "workId", Field(prefix, "scope.workId")),
          Boolean(scopeElement, "nameRegionsWithoutFace", false, Field(prefix, "scope.nameRegionsWithoutFace")),
          lifeStage,
          Text(scopeElement, "placeId", Field(prefix, "scope.placeId")));
    }

    var search = element.TryGetProperty("search", out var searchElement) && searchElement.ValueKind != JsonValueKind.Null
        ? ParseSearch(searchElement, Field(prefix, "search"))
        : null;
    var colorMatch = element.TryGetProperty("colorMatch", out var colorElement) && colorElement.ValueKind != JsonValueKind.Null
        ? new LibrarySearchRequest(LibrarySearchKinds.Color, null, null, Lab(colorElement, Field(prefix, "colorMatch")))
        : null;
    var distance = element.TryGetProperty("distance", out var distanceElement) && distanceElement.ValueKind != JsonValueKind.Null
        ? ParseDistance(distanceElement, Field(prefix, "distance"))
        : null;
    if (search?.Kind == LibrarySearchKinds.Color)
    {
      // A colour match is a scope, not a ranking: it can stand beside a picture search.
      if (colorMatch is not null)
      {
        throw new LibraryQueryValidationException(Field(prefix, "colorMatch"), "A query holds one colour match.");
      }

      colorMatch = search;
      search = null;
    }

    var sortGiven = Choice(element, "sort", Sorts, null, Field(prefix, "sort"));
    var direction = Choice(element, "direction", Directions, null, Field(prefix, "direction"));
    var isFileSort = IsFileSort(sortGiven);
    var groupByGiven = Choice(element, "groupBy", GroupBys, null, Field(prefix, "groupBy"));
    if (isFileSort && groupByGiven is not null && groupByGiven != "none")
    {
      throw new LibraryQueryValidationException(Field(prefix, "groupBy"), FileSortRequiresNoGroupingMessage);
    }

    if (groupByGiven == "none" && !isFileSort)
    {
      throw new LibraryQueryValidationException(Field(prefix, "sort"), NoGroupingRequiresFileSortMessage);
    }

    var groupBy = isFileSort ? "none" : groupByGiven ?? (search is null ? "date" : "match");
    if (groupBy == "match" && search is null)
    {
      groupBy = "date";
    }

    return new LibraryQueryRequest(
        selections,
        scope,
        search,
        colorMatch,
        StacksOf(element, Field(prefix, "stacks")),
        groupBy,
        sortGiven ?? "new",
        Boolean(element, "includeOutOfSight", false, Field(prefix, "includeOutOfSight")),
        ParseCounts(element, Field(prefix, "counts")),
        Text(element, "surface", Field(prefix, "surface")) ?? "default",
        distance,
        direction);
  }

  /// <summary>
  /// The level stacks fold at: one of photos, bursts, moments, lookAlikes or scenes; true is bursts and false every
  /// photo on its own. Bursts when it is missing.
  /// </summary>
  private static StackLevel StacksOf(JsonElement element, string field)
  {
    if (!element.TryGetProperty("stacks", out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
    {
      return StackLevel.Bursts;
    }

    return value.ValueKind switch
    {
      JsonValueKind.True => StackLevel.Bursts,
      JsonValueKind.False => StackLevel.Photos,
      JsonValueKind.String when StackLevels.Parse(value.GetString()) is { } level => level,
      _ => throw new LibraryQueryValidationException(field, $"stacks must be true, false or one of {string.Join(", ", StackLevels.Names)}."),
    };
  }

  /// <summary>A search request: { kind, value } where the value is the words, a minnex item id or a Lab colour.</summary>
  public static LibrarySearchRequest ParseSearch(JsonElement element, string field)
  {
    if (element.ValueKind != JsonValueKind.Object)
    {
      throw new LibraryQueryValidationException(field, "search must be { kind, value }.");
    }

    var kind = Choice(element, "kind", new[] { LibrarySearchKinds.Photos, LibrarySearchKinds.Like, LibrarySearchKinds.TextInPhotos, LibrarySearchKinds.Color }, null, $"{field}.kind")
        ?? throw new LibraryQueryValidationException($"{field}.kind", "search.kind is required: photos, like, textInPhotos or color.");
    element.TryGetProperty("value", out var value);
    switch (kind)
    {
      case LibrarySearchKinds.Like:
        var minnexItemId = value.ValueKind == JsonValueKind.String ? value.GetString()
            : value.ValueKind == JsonValueKind.Object ? Text(value, "minnexItemId", $"{field}.value.minnexItemId") : null;
        return string.IsNullOrWhiteSpace(minnexItemId)
            ? throw new LibraryQueryValidationException($"{field}.value", "A looks-like search needs the minnex item id.")
            : new LibrarySearchRequest(kind, null, minnexItemId, null);
      case LibrarySearchKinds.Color:
        return new LibrarySearchRequest(kind, null, null, Lab(value.ValueKind == JsonValueKind.Undefined ? element : value, $"{field}.value"));
      default:
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        return string.IsNullOrWhiteSpace(text)
            ? throw new LibraryQueryValidationException($"{field}.value", "A search needs words.")
            : new LibrarySearchRequest(kind, text, null, null);
    }
  }

  /// <summary>A distance filter: { minnexItemId, picture, timeSeconds?, positionMetres? }.</summary>
  public static LibraryDistanceRequest ParseDistance(JsonElement element, string field)
  {
    if (element.ValueKind != JsonValueKind.Object)
    {
      throw new LibraryQueryValidationException(field, "distance must be { minnexItemId, picture, timeSeconds, positionMetres }.");
    }

    var minnexItemId = element.TryGetProperty("minnexItemId", out var idElement) && idElement.ValueKind == JsonValueKind.String
        ? idElement.GetString()
        : null;
    if (string.IsNullOrWhiteSpace(minnexItemId))
    {
      throw new LibraryQueryValidationException($"{field}.minnexItemId", "The distance filter needs the minnex item id of the selected photo.");
    }

    if (!element.TryGetProperty("picture", out var pictureElement)
        || pictureElement.ValueKind != JsonValueKind.Number
        || !pictureElement.TryGetDouble(out var picture)
        || !double.IsFinite(picture)
        || picture < 0d
        || picture > 2d)
    {
      throw new LibraryQueryValidationException($"{field}.picture", "picture is a distance from 0 to 2.");
    }

    long? timeSeconds = null;
    if (element.TryGetProperty("timeSeconds", out var timeElement) && timeElement.ValueKind != JsonValueKind.Null)
    {
      if (timeElement.ValueKind != JsonValueKind.Number || !timeElement.TryGetInt64(out var parsedTime) || parsedTime < 0)
      {
        throw new LibraryQueryValidationException($"{field}.timeSeconds", "timeSeconds is a whole number of seconds, 0 or more.");
      }

      timeSeconds = parsedTime;
    }

    double? positionMetres = null;
    if (element.TryGetProperty("positionMetres", out var positionElement) && positionElement.ValueKind != JsonValueKind.Null)
    {
      if (positionElement.ValueKind != JsonValueKind.Number
          || !positionElement.TryGetDouble(out var parsedPosition)
          || !double.IsFinite(parsedPosition)
          || parsedPosition < 0d)
      {
        throw new LibraryQueryValidationException($"{field}.positionMetres", "positionMetres is a number of metres, 0 or more.");
      }

      positionMetres = parsedPosition;
    }

    return new LibraryDistanceRequest(minnexItemId, picture, timeSeconds, positionMetres);
  }

  /// <summary>A box on the map: { south, west, north, east, inferred? } in degrees.</summary>
  private static LibraryMapBox MapBox(JsonElement element, string field)
  {
    double? Degrees(string name) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;
    if (Degrees("south") is not { } south || Degrees("west") is not { } west || Degrees("north") is not { } north || Degrees("east") is not { } east
        || south > north || south < -90 || north > 90 || Math.Abs(west) > 180 || Math.Abs(east) > 180)
    {
      throw new LibraryQueryValidationException(field, "A map box holds south, west, north and east in degrees, with south ≤ north.");
    }

    var inferred = element.TryGetProperty("inferred", out var flag) && flag.ValueKind == JsonValueKind.True;
    return new LibraryMapBox(south, west, north, east, inferred);
  }

  /// <summary>A Lab colour: { lab: [L, a, b] } or [L, a, b].</summary>
  public static (double L, double A, double B) Lab(JsonElement element, string field)
  {
    var array = element.ValueKind == JsonValueKind.Object && element.TryGetProperty("lab", out var lab) ? lab : element;
    if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() != 3 || array.EnumerateArray().Any(value => value.ValueKind != JsonValueKind.Number))
    {
      throw new LibraryQueryValidationException(field, "A colour is { lab: [L, a, b] }.");
    }

    var values = array.EnumerateArray().Select(value => value.GetDouble()).ToArray();
    if (values[0] is < 0 or > 100 || Math.Abs(values[1]) > 200 || Math.Abs(values[2]) > 200)
    {
      throw new LibraryQueryValidationException(field, "L lies from 0 to 100, and a and b from −200 to 200.");
    }

    return (values[0], values[1], values[2]);
  }

  public static string Field(string prefix, string? name) =>
      string.IsNullOrEmpty(prefix) ? name ?? "body" : name is null ? prefix : $"{prefix}.{name}";

  public static string? Text(JsonElement element, string name, string field)
  {
    if (!element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
    {
      return null;
    }

    return value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
        ? value.GetString()
        : throw new LibraryQueryValidationException(field, $"{name} must be a non-empty string.");
  }

  public static bool Boolean(JsonElement element, string name, bool fallback, string field)
  {
    if (!element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
    {
      return fallback;
    }

    return value.ValueKind switch
    {
      JsonValueKind.True => true,
      JsonValueKind.False => false,
      _ => throw new LibraryQueryValidationException(field, $"{name} must be true or false."),
    };
  }

  public static string? Choice(JsonElement element, string name, IReadOnlyList<string> choices, string? fallback, string field)
  {
    var text = Text(element, name, field);
    if (text is null)
    {
      return fallback;
    }

    return choices.Contains(text, StringComparer.Ordinal)
        ? text
        : throw new LibraryQueryValidationException(field, $"{name} must be one of {string.Join(", ", choices)}.");
  }

  public static IReadOnlyList<string> Strings(JsonElement element, string field)
  {
    if (element.ValueKind != JsonValueKind.Array)
    {
      throw new LibraryQueryValidationException(field, "An array of strings is expected.");
    }

    var values = new List<string>(element.GetArrayLength());
    var index = 0;
    foreach (var value in element.EnumerateArray())
    {
      if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
      {
        throw new LibraryQueryValidationException($"{field}[{index}]", "A non-empty string is expected.");
      }

      values.Add(value.GetString()!);
      index++;
    }

    return values;
  }

  public static IReadOnlyList<int> Integers(JsonElement element, string field)
  {
    if (element.ValueKind != JsonValueKind.Array)
    {
      throw new LibraryQueryValidationException(field, "An array of ordinals is expected.");
    }

    var values = new List<int>(element.GetArrayLength());
    var index = 0;
    foreach (var value in element.EnumerateArray())
    {
      if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var ordinal) || ordinal < 0)
      {
        throw new LibraryQueryValidationException($"{field}[{index}]", "An ordinal is a whole number of 0 or more.");
      }

      values.Add(ordinal);
      index++;
    }

    return values;
  }

  private static IEnumerable<string> Ids(JsonElement selection, string name, string field)
  {
    if (!selection.TryGetProperty(name, out var values) || values.ValueKind == JsonValueKind.Null)
    {
      return Array.Empty<string>();
    }

    if (values.ValueKind != JsonValueKind.Array)
    {
      throw new LibraryQueryValidationException($"{field}.{name}", $"{name} must be an array of value ids.");
    }

    var ids = new List<string>();
    var index = 0;
    foreach (var value in values.EnumerateArray())
    {
      // A saved selection keeps { id, label }; a live one sends the ids.
      var id = value.ValueKind == JsonValueKind.String ? value.GetString()
          : value.ValueKind == JsonValueKind.Object && value.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String ? idElement.GetString()
          : null;
      if (string.IsNullOrWhiteSpace(id))
      {
        throw new LibraryQueryValidationException($"{field}.{name}[{index}]", "A value id is a non-empty string.");
      }

      ids.Add(id);
      index++;
    }

    return ids;
  }

  public static IReadOnlyList<FacetCountRequest> ParseCounts(JsonElement element, string field)
  {
    if (!element.TryGetProperty("counts", out var counts) || counts.ValueKind == JsonValueKind.Null)
    {
      return Array.Empty<FacetCountRequest>();
    }

    if (counts.ValueKind != JsonValueKind.Array)
    {
      throw new LibraryQueryValidationException(field, "counts must be an array of { dimension, levels, nodes }.");
    }

    var requests = new List<FacetCountRequest>();
    var index = 0;
    foreach (var request in counts.EnumerateArray())
    {
      var entry = $"{field}[{index}]";
      if (request.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(request.GetString()))
      {
        requests.Add(new FacetCountRequest(request.GetString()!));
      }
      else if (request.ValueKind == JsonValueKind.Object)
      {
        var dimension = Text(request, "dimension", $"{entry}.dimension")
            ?? throw new LibraryQueryValidationException($"{entry}.dimension", "A count request names its dimension.");
        requests.Add(new FacetCountRequest(
            dimension,
            request.TryGetProperty("levels", out var levels) && levels.ValueKind != JsonValueKind.Null ? Strings(levels, $"{entry}.levels") : null,
            request.TryGetProperty("nodes", out var nodes) && nodes.ValueKind != JsonValueKind.Null ? Strings(nodes, $"{entry}.nodes") : null));
      }
      else
      {
        throw new LibraryQueryValidationException(entry, "A count request is a dimension key or { dimension, levels, nodes }.");
      }

      index++;
    }

    return requests;
  }
}
