// The library queries behind the library routes (engine contract 3.3): library.query with its grid
// index, library.dimensions, library.tiles, library.suggest, library.representatives,
// library.picks, library.counts, timeline.segments and timeline.chapters. Each resolves the view query's scope (a person's page, an album, a trip, a
// workout, chosen minnex items), its search and its colour match against the library records and
// the searches, then asks the facet engine over the current library view.
//
// A newer request of the same route and surface cancels the older one, so a superseded query stops
// between its steps instead of finishing for nobody.

using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>A query that cannot run now: a search or match whose data the library does not have.</summary>
internal sealed class LibraryQueryUnavailableException : Exception
{
  public LibraryQueryUnavailableException(string code, string message)
      : base(message)
  {
    Code = code;
  }

  public string Code { get; }
}

/// <summary>A resolved view query: what the facet engine runs, and the search and distance filter it carries.</summary>
internal sealed record ResolvedLibraryQuery(LibraryQuery Query, string Grouping, JsonObject? Search, JsonObject? Distance = null);

/// <summary>One set of a picks read: a view query or chosen ordinals, how many picks it wants, or why it cannot be read.</summary>
internal sealed record LibraryPickRequest(LibraryQueryRequest? Query, IReadOnlyList<int>? Ordinals, int Count, LibraryQueryValidationException? Error = null);

/// <summary>The library queries.</summary>
internal sealed class LibraryQueries
{
  /// <summary>The most tiles one window asks for.</summary>
  public const int MaxTiles = 500;

  /// <summary>Representatives are picked from an even sample of at most this many minnex items.</summary>
  public const int RepresentativeSample = 400;

  /// <summary>The most value rows a suggestion list holds.</summary>
  public const int SuggestedValues = 12;

  /// <summary>The most minnex item ids one ids read gives.</summary>
  public const int MaxIds = 50_000;

  /// <summary>The most sets one picks read answers.</summary>
  public const int MaxPickRequests = 120;

  /// <summary>How many chapter answers are kept: a page asks for the same few again and again.</summary>
  private const int KeptChapterAnswers = 4;

  private readonly string databasePath;
  private readonly LibraryFeed feed;
  private readonly LibrarySearches searches;
  private readonly IReadOnlyList<IRepresentativeSource> representativeSources;
  private readonly IReadOnlyList<ILibraryTilePart> tileParts;
  private readonly MapPointIndex? mapPoints;
  private readonly CopyDescriptorIndex? copyDescriptors;
  private readonly EngineWorkPhotos workPhotos;
  private readonly ThumbnailServingCache? thumbnailCache;
  private readonly ConcurrentDictionary<string, CancellationTokenSource> surfaces = new(StringComparer.Ordinal);
  private readonly object dimensionsGate = new();
  private (FacetIndex Index, long Version, string Keys, byte[] Json, string Tag)? dimensionsCache;
  private readonly ConcurrentDictionary<string, DimensionPart> dimensionParts = new(StringComparer.Ordinal);
  private readonly object chaptersGate = new();
  private readonly LinkedList<(long Version, string IndexKey, object Trips, string RequestKey, string Json)> chapterAnswers = new();
  private readonly object libraryGate = new();
  private (FacetIndex Index, long Version, OrdinalBitmap Set)? librarySet;
  private (FacetIndex Index, long Version, OrdinalBitmap Set)? standInSet;
  private readonly object resultsGate = new();
  private readonly List<(FacetIndex Index, long Version, string Key, int[] Members)> keptResults = new();
  private readonly object albumsGate = new();
  private (FacetIndex Index, long Version, long Intents, string Json)? albumsCache;
  private readonly object personStagesGate = new();
  private readonly LinkedList<(FacetIndex Index, long Version, long Intents, string PersonId, Dictionary<string, OrdinalBitmap> Stages)> personStagesCache = new();
  private const int KeptPersonStageMaps = 8;
  private readonly object placeSubtreeGate = new();
  private readonly LinkedList<(FacetIndex Index, long Version, long Intents, string PlaceId, OrdinalBitmap Set)> placeSubtreeCache = new();
  private const int KeptPlaceSubtrees = 16;
  private readonly object connectedFoldersGate = new();
  private Dictionary<string, bool>? connectedFoldersCache;
  private long connectedFoldersCheckedAt;
  private bool connectedFoldersRefreshing;
  private const long ConnectedFoldersTtlMs = 5_000;

  public LibraryQueries(
      string databasePath,
      LibraryFeed feed,
      LibrarySearches searches,
      IEnumerable<IRepresentativeSource>? representativeSources = null,
      IEnumerable<ILibraryTilePart>? tileParts = null,
      MapPointIndex? mapPoints = null,
      EngineWorkPhotos? workPhotos = null,
      CopyDescriptorIndex? copyDescriptors = null,
      ThumbnailServingCache? thumbnailCache = null)
  {
    this.mapPoints = mapPoints;
    this.copyDescriptors = copyDescriptors;
    this.workPhotos = workPhotos ?? new EngineWorkPhotos(databasePath);
    this.thumbnailCache = thumbnailCache;
    this.databasePath = databasePath;
    this.feed = feed;
    this.searches = searches;
    this.representativeSources = representativeSources?.ToArray() ?? Array.Empty<IRepresentativeSource>();
    this.tileParts = tileParts?.ToArray() ?? Array.Empty<ILibraryTilePart>();
  }

  public LibraryFeed Feed => feed;

  public LibrarySearches Searches => searches;

  /// <summary>
  /// Starts a request of a route for a surface: a request of the same route and surface still
  /// running is cancelled. Dispose the returned scope when the request ends.
  /// </summary>
  public SupersedingScope Begin(string route, string surface, CancellationToken requestAborted)
  {
    var key = route + "\n" + surface;
    var source = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
    CancellationTokenSource? previous = null;
    surfaces.AddOrUpdate(key, source, (_, existing) =>
    {
      previous = existing;
      return source;
    });
    if (previous is not null && !ReferenceEquals(previous, source))
    {
      try
      {
        previous.Cancel();
      }
      catch (ObjectDisposedException)
      {
        // The older request ended meanwhile.
      }
    }

    return new SupersedingScope(this, key, source);
  }

  /// <summary>library.query: the result of the view query as a grid index.</summary>
  /// <param name="picks">Pick scores to add as the column <c>pick</c> (one byte per tile: 0 without a score, else the score plus 1).</param>
  /// <param name="columns">The columns asked for beyond the default ones (see <see cref="GridIndexContext"/>).</param>
  public async Task<LibraryGridIndex> QueryAsync(LibraryQueryRequest request, CancellationToken cancellationToken, LibraryPickColumn? picks = null, IReadOnlySet<string>? columns = null)
  {
    await feed.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
    var resolved = await ResolveAsync(request, cancellationToken).ConfigureAwait(false);
    var view = resolved.Query.FileSort is { } fileSort
        ? await feed.EnsureFileSortAsync(fileSort, cancellationToken).ConfigureAwait(false)
        : feed.View;
    var result = new LibraryQueryEngine(view.Index).Query(resolved.Query, request.Counts.Count > 0 ? request.Counts : null, cancellationToken);
    var index = LibraryGridIndex.Build(view, result, new GridIndexContext(resolved.Grouping, ConnectedSourceFolders(view), resolved.Search, columns, resolved.Distance));
    return picks is null ? index : index.With("pick", picks.OfTiles(result, cancellationToken));
  }

  /// <summary>Turns the view query into the facet engine's query: scope nodes and sets, the search and the grouping.</summary>
  public async Task<ResolvedLibraryQuery> ResolveAsync(LibraryQueryRequest request, CancellationToken cancellationToken)
  {
    var nodes = new List<FacetNodeRef>();
    var sets = new List<OrdinalBitmap>();
    var scope = request.Scope;
    if (scope.PersonId is { } personId)
    {
      nodes.Add(new FacetNodeRef("person", $"person:{personId}"));
      if (scope.LifeStage is { } personStage)
      {
        sets.Add(PersonStageSet(personId, personStage, cancellationToken));
      }
    }
    else if (scope.LifeStage is { } lifeStage)
    {
      nodes.Add(new FacetNodeRef(FaceAgeFacetSource.DimensionKey, FaceAgeFacetSource.NodeId(lifeStage)));
    }

    if (scope.TripId is { } tripId)
    {
      nodes.Add(new FacetNodeRef("trip", $"trip:{tripId}"));
    }

    if (scope.PlaceId is { } placeId)
    {
      sets.Add(PlaceSubtreeSet(placeId, cancellationToken));
    }

    if (scope.ActivityId is { } activityId)
    {
      nodes.Add(new FacetNodeRef("workout", $"workout:{activityId}"));
    }

    if (scope.AlbumId is { } albumId)
    {
      sets.Add(await AlbumSetAsync(albumId, request.LiftedDefaults, cancellationToken).ConfigureAwait(false));
    }

    if (scope.NameRegionsWithoutFace)
    {
      sets.Add(NameRegionsWithoutFaceSet());
    }

    if (scope.MinnexItemIds is { } minnexItemIds)
    {
      sets.Add(OrdinalsOf(minnexItemIds));
    }

    if (scope.Ordinals is { } ordinals)
    {
      sets.Add(OrdinalBitmap.FromUnsorted(ordinals));
    }

    if (scope.WorkId is { } workId)
    {
      // A background work's photos; a job about the whole library has no photos of its own.
      sets.Add(workPhotos.Of(workId)?.Photos ?? throw new LibraryQueryValidationException("scope.workId", $"Work '{workId}' was not found, or it has no photos of its own: it is about the whole library."));
    }

    if (scope.MapBox is { } box)
    {
      if (mapPoints is null)
      {
        throw new LibraryQueryUnavailableException("map_not_available", "This library has no map of its photos, so a map box cannot narrow it.");
      }

      // A photo a rough sort placed shows as its area, never also as a place found from the photos around it (RoughPlaces).
      var inBox = OrdinalBitmap.FromUnsorted(mapPoints.Current().OrdinalsIn(box.South, box.West, box.North, box.East, box.Inferred));
      sets.Add(box.Inferred ? feed.View.Index.Without(PlaceFacetSources.PlaceKey, RoughPlaces.FacetGroup, inBox) : inBox);
    }

    JsonObject? searchInfo = null;
    if (request.ColorMatch?.Lab is { } lab)
    {
      var matched = searches.Color(lab, cancellationToken);
      if (!matched.Available)
      {
        throw new LibraryQueryUnavailableException("color_match_not_available", matched.Reason!);
      }

      sets.Add(OrdinalBitmap.FromUnsorted(matched.Ordinals));
    }

    JsonObject? distanceInfo = null;
    if (request.Distance is { } distance)
    {
      var evaluated = await LibraryDistanceEvaluator.EvaluateAsync(
          databasePath,
          feed.View,
          copyDescriptors,
          mapPoints,
          distance,
          cancellationToken).ConfigureAwait(false);
      sets.Add(evaluated.Matches);
      distanceInfo = evaluated.Header;
    }

    LibrarySearch? search = null;
    if (request.Search is { } wanted)
    {
      var found = await SearchAsync(wanted, cancellationToken).ConfigureAwait(false);
      if (!found.Available)
      {
        throw new LibraryQueryUnavailableException("search_not_available", found.Reason!);
      }

      search = found.ToSearch();
      searchInfo = new JsonObject
      {
        ["kind"] = wanted.Kind,
        ["value"] = wanted.Text ?? wanted.MinnexItemId,
        ["matches"] = found.Ordinals.Length,
        ["tierRule"] = new JsonObject
        {
          ["kind"] = found.Tiers.Kind == MatchTierKind.Absolute ? "absolute" : "belowBest",
          ["best"] = found.Tiers.Best,
          ["good"] = found.Tiers.Good,
        },
      };
    }

    var grouping = request.GroupBy;
    var fileSort = FileSorts.TryParse(request.Sort);
    var sortDirection = FileSorts.TryParseDirection(request.Direction);
    var query = new LibraryQuery
    {
      Selections = request.Selections,
      Scope = new LibraryScope { Nodes = nodes, Sets = sets },
      Search = search,
      Stacks = request.Stacks,
      GroupBy = grouping switch
      {
        "none" when fileSort is not null => LibraryGrouping.None,
        "match" when search is not null => LibraryGrouping.Match,
        "date" or "match" or "none" => LibraryGrouping.Date,
        _ => LibraryGrouping.Dimension,
      },
      GroupDimension = GroupDimensionOf(grouping),
      Sort = request.Sort switch
      {
        "old" => LibrarySort.Oldest,
        "count" => LibrarySort.Count,
        "name" => LibrarySort.Name,
        _ => LibrarySort.Newest,
      },
      FileSort = grouping == "none" ? fileSort : null,
      SortDirection = sortDirection,
      IncludeVeiled = request.IncludeOutOfSight,
      LiftedDefaults = request.LiftedDefaults,
    };
    var effectiveGrouping = query.GroupBy switch
    {
      LibraryGrouping.None => "none",
      LibraryGrouping.Match => "match",
      LibraryGrouping.Dimension => grouping,
      _ => "date",
    };
    return new ResolvedLibraryQuery(query, effectiveGrouping, searchInfo, distanceInfo);
  }

  /// <summary>The facet dimension a view grouping reads, or null for date, match and flat ungrouped queries.</summary>
  internal static string? GroupDimensionOf(string grouping) => grouping switch
  {
    "date" or "match" or "none" => null,
    "folder" => ItemFolderFacetSource.DimensionKey,
    _ => grouping,
  };

  /// <summary>Runs one search of the view query.</summary>
  public Task<LibrarySearchResult> SearchAsync(LibrarySearchRequest search, CancellationToken cancellationToken) => search.Kind switch
  {
    LibrarySearchKinds.Photos => searches.PhotosAsync(search.Text!, cancellationToken),
    LibrarySearchKinds.Like => searches.LikeAsync(search.MinnexItemId!, cancellationToken),
    LibrarySearchKinds.TextInPhotos => Task.FromResult(searches.TextInPhotos(search.Text!, cancellationToken)),
    _ => Task.FromResult(searches.Color(search.Lab!.Value, cancellationToken)),
  };

  /// <summary>library.tiles: the tile window for at most 500 ordinals.</summary>
  public JsonObject Tiles(IReadOnlyList<int> ordinals, string baseUrl, CancellationToken cancellationToken)
  {
    if (ordinals.Count > MaxTiles)
    {
      throw new LibraryQueryValidationException("ordinals", $"A tile window holds at most {MaxTiles} ordinals.");
    }

    var view = feed.View;
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var tiles = TileJsons(connection, view, ordinals, baseUrl, cancellationToken);
    return new JsonObject { ["version"] = view.Index.Version, ["tiles"] = new JsonArray(tiles.Select(tile => (JsonNode?)tile.Tile).ToArray()) };
  }

  /// <summary>
  /// library.tiles with only the ids: the minnex item id of each ordinal in the order given, unknown
  /// ordinals passed over, for a choice of many photos that an intent command takes by id.
  /// </summary>
  public JsonObject Ids(IReadOnlyList<int> ordinals)
  {
    if (ordinals.Count > MaxIds)
    {
      throw new LibraryQueryValidationException("ordinals", $"One ids read holds at most {MaxIds} ordinals.");
    }

    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT m.id FROM json_each($ordinals) AS wanted JOIN minnex_items AS m ON m.ordinal = wanted.value ORDER BY wanted.key;";
    command.Parameters.AddWithValue("$ordinals", JsonSerializer.Serialize(ordinals));
    var ids = new JsonArray();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return new JsonObject { ["version"] = feed.View.Index.Version, ["minnexItemIds"] = ids };
  }

  /// <summary>
  /// What the library shows with nothing asked for (the default view's minnex items), kept until the
  /// library view changes: the tiles and picks read it to tell veiled minnex items.
  /// </summary>
  internal OrdinalBitmap LibrarySet(LibraryView view, CancellationToken cancellationToken)
  {
    var index = view.Index;
    var version = index.Version;
    lock (libraryGate)
    {
      if (librarySet is { } known && ReferenceEquals(known.Index, index) && known.Version == version)
      {
        return known.Set;
      }
    }

    var set = new LibraryQueryEngine(index).ResultSet(LibraryQuery.Library, cancellationToken);
    lock (libraryGate)
    {
      librarySet = (index, version, set);
    }

    return set;
  }

  /// <summary>The minnex items that may stand for a set of chosen ordinals: the default view, with left-out minnex items kept in.</summary>
  internal OrdinalBitmap StandInSet(LibraryView view, CancellationToken cancellationToken)
  {
    var index = view.Index;
    var version = index.Version;
    lock (libraryGate)
    {
      if (standInSet is { } known && ReferenceEquals(known.Index, index) && known.Version == version)
      {
        return known.Set;
      }
    }

    var query = LibraryQuery.Library.WithSelection(ExportFacetSource.DimensionKey, FacetSelection.Of(new[] { ExportFacetSource.InId, ExportFacetSource.LeftOutId }));
    var set = new LibraryQueryEngine(index).ResultSet(query, cancellationToken);
    lock (libraryGate)
    {
      standInSet = (index, version, set);
    }

    return set;
  }

  /// <summary>The display data of the tiles of ordinals, in the order given; ordinals that name no minnex item are passed over.</summary>
  private List<(int Ordinal, JsonObject Tile)> TileJsons(SqliteConnection connection, LibraryView view, IReadOnlyList<int> ordinals, string baseUrl, CancellationToken cancellationToken)
  {
    var cacheGeneration = thumbnailCache?.CaptureGeneration() ?? 0;
    var connected = ConnectedSourceFolders(connection, view);
    var tiles = new List<(int Ordinal, JsonObject Tile)>(ordinals.Count);
    var records = new Dictionary<int, TileRecord>(ordinals.Count);
    using var snapshot = PipelineSqlite.ReadSnapshot(connection);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT m.ordinal, m.id, m.display_name, m.duration_seconds, m.state,
                 (SELECT MIN(tier.generated_at) FROM thumbnail_artifacts AS tier WHERE tier.revision_id = m.shown_revision_id AND tier.size_tier <> 'display'),
                 shown.file_format,
                 (SELECT turn.quarter_turns FROM file_copy_intent AS turn WHERE turn.file_copy_id = shown.id),
                 export.minnex_item_id,
                 fav.minnex_item_id,
                 m.shown_revision_id
          FROM json_each($ordinals) AS wanted
          JOIN minnex_items AS m ON m.ordinal = wanted.value
          LEFT JOIN file_copy_revisions AS shown_revision ON shown_revision.id = m.shown_revision_id
          LEFT JOIN file_copies AS shown ON shown.id = COALESCE(shown_revision.file_copy_id, m.canonical_file_copy_id)
          LEFT JOIN item_export_intent AS export ON export.minnex_item_id = m.id
          LEFT JOIN item_favorite_intent AS fav ON fav.minnex_item_id = m.id;
          """;
      command.Parameters.AddWithValue("$ordinals", JsonSerializer.Serialize(ordinals));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        records[reader.GetInt32(0)] = new TileRecord(
            reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetDouble(3),
            reader.GetString(4) == "active",
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? 0 : reader.GetInt32(7),
            !reader.IsDBNull(8),
            !reader.IsDBNull(9),
            reader.IsDBNull(10) ? null : reader.GetString(10));
      }
    }

    var found = ordinals.Where(records.ContainsKey).ToArray();
    var ids = found.Select(ordinal => records[ordinal].MinnexItemId).ToArray();
    var parts = tileParts.Select(part => (part.Name, Values: part.Read(connection, ids, cancellationToken))).ToArray();
    // A tile kept out of sight is veiled, and the surfaces outside the grid leave it out instead of blurring it. Its
    // veil is read from the library itself, so a photo the Library has not taken in yet (one arriving in the Incoming
    // view) is blurred or drawn exactly as it will be.
    var keptOut = ShownItems.KeptOutOf(connection, ids);
    var veils = SensitivityRowSource.VeilFlags(connection, SensitivitySettingsStore.Read(connection), ids);
    if (thumbnailCache is not null && records.Count > 0)
    {
      PrimeThumbnailCache(connection, records.Values, keptOut, cacheGeneration, cancellationToken);
    }
    var stackIds = view.Index.StackIds;
    var rows = view.Rows;
    var labels = rows.RoughLabels;
    for (var position = 0; position < found.Length; position++)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var ordinal = found[position];
      var record = records[ordinal];
      var flags = (rows.FlagsOf(ordinal) & ~TileFlags.Blurred) | veils[record.MinnexItemId];
      var folder = rows.SourceFolderOf(ordinal);
      if (folder != 0 && folder < connected.Count && !connected[folder])
      {
        flags |= TileFlags.NotConnected;
      }

      var version = ThumbnailServingCache.BuildVersion(record.TierVersion, record.QuarterTurns);
      var itemUrl = $"{baseUrl}/api/app/minnex-items/{Uri.EscapeDataString(record.MinnexItemId)}";
      var color = rows.ColorOf(ordinal);
      var roughLabel = rows.RoughLabelOf(ordinal);
      var stackId = ordinal < stackIds.Length ? stackIds[ordinal] : 0;
      var tile = new JsonObject
      {
        ["ordinal"] = ordinal,
        ["minnexItemId"] = record.MinnexItemId,
        ["displayName"] = record.DisplayName,
        ["inView"] = view.Index.ContainsItem(ordinal),
        ["thumbnailVersion"] = version,
        ["thumbnailUrl"] = version is null ? null : $"{itemUrl}/thumbnail?size={ThumbnailTiers.Medium}&v={version}",
        ["tileColor"] = (color & 0x0100_0000u) == 0 ? null : "#" + (color & 0x00FF_FFFFu).ToString("x6", CultureInfo.InvariantCulture),
        ["aspect"] = rows.AspectOf(ordinal) / 1000.0,
        ["copies"] = rows.CopiesOf(ordinal),
        ["stackId"] = stackId == 0 ? null : stackId,
        ["quarterTurns"] = record.QuarterTurns,
        ["video"] = (flags & TileFlags.Video) != 0,
        ["motion"] = (flags & TileFlags.Motion) != 0,
        ["durationSeconds"] = (flags & TileFlags.Video) != 0 ? record.DurationSeconds : null,
        ["fileState"] = (flags & TileFlags.OriginalMissing) != 0 ? ShownStates.OriginalMissing
            : (flags & TileFlags.NotConnected) != 0 ? ShownStates.NotConnected
            : (flags & TileFlags.InTheCloud) != 0 ? ShownStates.InTheCloud
            : ShownStates.Present,
        ["excluded"] = record.Excluded,
        ["favorite"] = record.Favorite,
        ["blurred"] = (flags & TileFlags.Blurred) != 0,
        ["veiled"] = !record.Active || keptOut.Contains(record.MinnexItemId),
        ["inferredPlace"] = (flags & TileFlags.InferredPlace) != 0,
        ["hasUserIntent"] = (flags & TileFlags.HasUserIntent) != 0,
        ["raw"] = (flags & TileFlags.Raw) != 0,
        ["proRaw"] = (flags & TileFlags.ProRaw) != 0,
        ["slowMotion"] = (flags & TileFlags.SlowMotion) != 0,
        ["scan"] = (flags & TileFlags.Scan) != 0,
        ["roughDate"] = roughLabel == 0 || roughLabel > labels.Count ? null : RoughJson(labels[roughLabel - 1]),
        ["flags"] = (uint)flags,
      };
      foreach (var (name, values) in parts)
      {
        tile[name] = values[position]?.DeepClone();
      }

      tiles.Add((ordinal, tile));
    }

    return tiles;
  }

  /// <summary>
  /// library.dimensions: the dimensions that have values, or every dimension with
  /// <paramref name="withEmpty"/> (Settings orders and hides filters before the library has photos), with the
  /// trees of the keys asked for (all when none, and none without <paramref name="withNodes"/>), and a tag of the
  /// answer's bytes. Each dimension's tree is written once and kept until that tree changes, so a change to one
  /// dimension writes only its own tree again.
  /// </summary>
  public (byte[] Json, string Tag) Dimensions(IReadOnlyList<string>? keys, bool withNodes = true, bool withEmpty = false)
  {
    var view = feed.View;
    var index = view.Index;
    var version = index.Version;
    var sensitivityEnabled = false;
    try
    {
      using var connection = PipelineSqlite.OpenRead(databasePath);
      sensitivityEnabled = SensitivitySettingsStore.Read(connection).Checking;
    }
    catch (SqliteException)
    {
    }

    var cacheKey = (sensitivityEnabled ? "S" : "s") + (withNodes ? "+" : "-") + (withEmpty ? "e" : "") + (keys is null ? "*" : string.Join('\n', keys));
    lock (dimensionsGate)
    {
      if (dimensionsCache is { } cached && ReferenceEquals(cached.Index, index) && cached.Version == version && cached.Keys == cacheKey)
      {
        return (cached.Json, cached.Tag);
      }
    }

    using var buffer = new MemoryStream();
    using (var writer = new Utf8JsonWriter(buffer))
    {
      writer.WriteStartObject();
      writer.WriteNumber("version", version);
      writer.WriteStartArray("dimensions");
      var position = 0;
      foreach (var definition in index.Dimensions.OrderBy(definition => PanelOrder(definition.Key)))
      {
        if (definition.Key == AiDimensions.Sensitive && !sensitivityEnabled)
        {
          continue;
        }

        var hasValues = index.HasValues(definition.Key);
        if (!hasValues && !withEmpty)
        {
          continue;
        }

        var part = PartOf(index, definition);
        writer.WriteStartObject();
        writer.WriteString("key", definition.Key);
        writer.WriteNumber("position", position++);
        writer.WriteString("label", definition.Label);
        writer.WriteString("chipTag", definition.ChipTag);
        writer.WriteString("kind", definition.Kind.ToString().ToLowerInvariant());
        writer.WriteBoolean("naturalOrder", definition.Has(FacetDimensionOptions.NaturalOrder));
        writer.WriteBoolean("multiValued", definition.Has(FacetDimensionOptions.MultiValued));
        writer.WriteBoolean("collapsedByDefault", definition.Has(FacetDimensionOptions.CollapsedByDefault));
        writer.WriteBoolean("hidden", definition.Has(FacetDimensionOptions.Hidden));
        writer.WriteBoolean("hiddenValuesVeilItems", definition.Has(FacetDimensionOptions.HiddenValuesVeilItems));
        writer.WriteString("presentation", definition.Presentation.ToString().ToLowerInvariant());
        writer.WriteStartArray("defaultExclusions");
        foreach (var id in index.DefaultExclusions(definition.Key))
        {
          writer.WriteStringValue(id);
        }

        writer.WriteEndArray();
        writer.WriteBoolean("hasMissingValue", part.HasMissingValue);
        writer.WriteBoolean("hasValues", hasValues);
        // The tree's version: it moves when a value is added, renamed, moved, hidden or taken away, so a reader that
        // keeps the tree reads it again only then.
        writer.WriteNumber("treeStamp", part.TreeStamp);
        if (withNodes && (keys is null || keys.Contains(definition.Key, StringComparer.Ordinal)))
        {
          writer.WritePropertyName("nodes");
          writer.WriteRawValue(part.Nodes, skipInputValidation: true);
        }

        writer.WriteEndObject();
      }

      writer.WriteEndArray();
      writer.WriteEndObject();
    }

    var json = buffer.ToArray();
    // The version is left out of the tag: an answer whose trees and dimensions are the same is the same.
    var afterVersion = Array.IndexOf(json, (byte)',');
    var tag = $"\"{Convert.ToHexStringLower(SHA256.HashData(json.AsSpan(afterVersion)))[..32]}\"";
    lock (dimensionsGate)
    {
      dimensionsCache = (index, version, cacheKey, json, tag);
    }

    return (json, tag);
  }

  /// <summary>The written tree of a dimension: the kept one while the tree did not change, else written now.</summary>
  private DimensionPart PartOf(FacetIndex index, FacetDimensionDefinition definition)
  {
    var (treeStamp, stamp) = index.StampsOf(definition.Key);
    if (dimensionParts.TryGetValue(definition.Key, out var kept) && ReferenceEquals(kept.Index, index) && kept.TreeStamp == treeStamp && kept.Stamp == stamp)
    {
      return kept;
    }

    var nodes = Tree(index, definition.Key);
    using var buffer = new MemoryStream();
    using (var writer = new Utf8JsonWriter(buffer))
    {
      writer.WriteStartArray();
      foreach (var node in nodes)
      {
        writer.WriteStartObject();
        writer.WriteString("id", node.Id);
        writer.WriteString("label", node.Label);
        if (node.ParentId is null)
        {
          writer.WriteNull("parentId");
        }
        else
        {
          writer.WriteString("parentId", node.ParentId);
        }

        writer.WriteNumber("order", node.Order);
        if (node.Note is not null)
        {
          writer.WriteString("note", node.Note);
        }

        if (node.Swatch is not null)
        {
          writer.WriteString("swatch", node.Swatch);
        }

        if ((node.Flags & FacetNodeFlags.Missing) != 0)
        {
          writer.WriteBoolean("missing", true);
        }

        if ((node.Flags & FacetNodeFlags.OrderedChildren) != 0)
        {
          writer.WriteBoolean("ordered", true);
        }

        writer.WriteBoolean("hasChildren", node.HasChildren);
        if (node.GroupId is not null && definition.Grouped)
        {
          writer.WriteString("groupId", node.GroupId);
        }

        writer.WriteEndObject();
      }

      writer.WriteEndArray();
    }

    var part = new DimensionPart(index, treeStamp, stamp, buffer.ToArray(), nodes.Any(node => (node.Flags & FacetNodeFlags.Missing) != 0));
    dimensionParts[definition.Key] = part;
    Interlocked.Increment(ref dimensionTreesWritten);
    return part;
  }

  private int dimensionTreesWritten;

  /// <summary>How many dimension trees were written, for the tests of what is kept.</summary>
  internal int DimensionTreesWritten => Volatile.Read(ref dimensionTreesWritten);

  /// <summary>library.suggest: value rows, the "photos showing" row and the "written in the photo" row.</summary>
  public async Task<JsonObject> SuggestAsync(string text, LibraryQueryRequest request, CancellationToken cancellationToken)
  {
    await feed.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
    var trimmed = text.Trim();
    var rows = new JsonArray();
    if (trimmed.Length < 2)
    {
      return new JsonObject { ["text"] = text, ["rows"] = rows };
    }

    var resolved = await ResolveAsync(request with { Search = null }, cancellationToken).ConfigureAwait(false);
    var view = feed.View;
    var engine = new LibraryQueryEngine(view.Index);
    var values = engine.Suggest(trimmed, resolved.Query, SuggestedValues, cancellationToken);
    foreach (var value in values)
    {
      rows.Add(new JsonObject
      {
        ["kind"] = "value",
        ["dimension"] = value.Dimension,
        ["chipTag"] = view.Index.FindDimension(value.Dimension)?.ChipTag,
        ["nodeId"] = value.NodeId,
        ["label"] = value.Label,
        ["count"] = value.Count,
        ["prefix"] = value.Prefix,
      });
    }

    // "Photos showing …" from the third character: last when the first value starts with the text, else first.
    if (trimmed.Length >= 3)
    {
      var photosRow = new JsonObject
      {
        ["kind"] = "photos",
        ["text"] = trimmed,
        ["available"] = searches.PictureSearchUnavailable is null,
        ["reason"] = searches.PictureSearchUnavailable,
      };
      if (values.Count > 0 && values[0].Prefix)
      {
        rows.Add(photosRow);
      }
      else
      {
        rows.Insert(0, photosRow);
      }
    }

    // "… written in the photo", counted among the minnex items the query shows, second (first when alone).
    var written = searches.TextInPhotos(trimmed, cancellationToken);
    var writtenCount = written.Ordinals.Length == 0
        ? 0
        : engine.ResultSet(resolved.Query with { Scope = resolved.Query.Scope with { Sets = resolved.Query.Scope.Sets.Append(OrdinalBitmap.FromUnsorted(written.Ordinals)).ToArray() } }, cancellationToken).Cardinality;
    if (writtenCount > 0)
    {
      rows.Insert(Math.Min(1, rows.Count), new JsonObject { ["kind"] = "text", ["text"] = trimmed, ["count"] = writtenCount });
    }

    return new JsonObject { ["text"] = text, ["rows"] = rows };
  }

  /// <summary>library.representatives: n minnex items that stand for a query's result or for chosen ordinals.</summary>
  public async Task<JsonObject> RepresentativesAsync(LibraryQueryRequest? request, IReadOnlyList<int>? ordinals, int count, CancellationToken cancellationToken)
  {
    RequireCount(count);
    await feed.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
    var view = feed.View;
    var ordered = await OrderedAsync(view, request, ordinals, cancellationToken).ConfigureAwait(false);
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var picks = Pick(connection, view, ordered, count, cancellationToken);
    return new JsonObject
    {
      ["count"] = ordered.Length,
      ["representatives"] = new JsonArray(picks.Select(pick => (JsonNode?)new JsonObject
      {
        ["minnexItemId"] = pick.MinnexItemId,
        ["ordinal"] = pick.Ordinal,
        ["pickScore"] = Math.Round(pick.PickScore, 3),
      }).ToArray()),
    };
  }

  /// <summary>
  /// library.picks: for each request, the best photos of a view or of chosen ordinals that may stand
  /// as a cover or a preview (never one drawn blurred, which a sensitive photo and one without an
  /// assessment are, or one without a thumbnail), as tiles, with the count of the set. Every request is answered from one library view;
  /// a request that cannot run answers its own error and the others still answer.
  /// </summary>
  public async Task<JsonObject> PicksAsync(IReadOnlyList<LibraryPickRequest> requests, string baseUrl, CancellationToken cancellationToken)
  {
    if (requests.Count > MaxPickRequests)
    {
      throw new LibraryQueryValidationException("requests", $"One picks read answers at most {MaxPickRequests} requests.");
    }

    await feed.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
    var view = feed.View;
    var answers = new JsonObject[requests.Count];
    var chosen = new (int Count, (int Ordinal, double PickScore)[] Picks)?[requests.Count];
    // The sets are ordered and picked side by side, each over its own connection; their tiles are read once.
    var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2), CancellationToken = cancellationToken };
    await Parallel.ForEachAsync(Enumerable.Range(0, requests.Count), parallel, async (position, token) =>
    {
      var request = requests[position];
      try
      {
        if (request.Error is { } invalid)
        {
          throw invalid;
        }

        RequireCount(request.Count);
        var ordered = await OrderedAsync(view, request.Query, request.Ordinals, token).ConfigureAwait(false);
        using var setConnection = PipelineSqlite.OpenRead(databasePath);
        // A few more than wanted, so a sensitive pick can be passed over.
        var picks = Pick(setConnection, view, ordered, request.Count + 3, token);
        chosen[position] = (ordered.Length, picks.Select(pick => (pick.Ordinal, pick.PickScore)).ToArray());
      }
      catch (LibraryQueryValidationException ex)
      {
        answers[position] = PickError("VALIDATION_ERROR", ex.Message, ex.Field);
      }
      catch (LibraryQueryUnavailableException ex)
      {
        answers[position] = PickError(ex.Code, ex.Message, null);
      }
    }).ConfigureAwait(false);

    using var connection = PipelineSqlite.OpenRead(databasePath);
    var wanted = chosen.Where(entry => entry is not null).SelectMany(entry => entry!.Value.Picks.Select(pick => pick.Ordinal)).Distinct().ToArray();
    var tiles = TileJsons(connection, view, wanted, baseUrl, cancellationToken).ToDictionary(entry => entry.Ordinal, entry => entry.Tile);
    for (var position = 0; position < requests.Count; position++)
    {
      if (chosen[position] is not { } entry)
      {
        continue;
      }

      var shown = new JsonArray();
      foreach (var (ordinal, pickScore) in entry.Picks)
      {
        if (shown.Count == requests[position].Count)
        {
          break;
        }

        if (tiles.TryGetValue(ordinal, out var tile)
            && tile["veiled"]?.GetValue<bool>() != true
            && tile["blurred"]?.GetValue<bool>() != true && tile["thumbnailUrl"] is not null)
        {
          var copy = tile.Parent is null ? tile : tile.DeepClone().AsObject();
          copy["pickScore"] = Math.Round(pickScore, 3);
          shown.Add(copy);
        }
      }

      answers[position] = new JsonObject { ["count"] = entry.Count, ["tiles"] = shown };
    }

    return new JsonObject { ["version"] = view.Index.Version, ["answers"] = new JsonArray(answers.Select(answer => (JsonNode?)answer).ToArray()) };
  }

  private static JsonObject PickError(string code, string message, string? field) => new()
  {
    ["count"] = 0,
    ["tiles"] = new JsonArray(),
    ["error"] = new JsonObject { ["code"] = code, ["message"] = message, ["field"] = field },
  };

  private static void RequireCount(int count)
  {
    if (count is < 1 or > 100)
    {
      throw new LibraryQueryValidationException("n", "n must lie from 1 to 100.");
    }
  }

  /// <summary>The minnex items a set of representatives is picked from: chosen ordinals in their order, or a query's result in display order.</summary>
  private async Task<int[]> OrderedAsync(LibraryView view, LibraryQueryRequest? request, IReadOnlyList<int>? ordinals, CancellationToken cancellationToken)
  {
    if (ordinals is not null)
    {
      // Chosen minnex items keep their order; veiled ones never stand for them.
      var visible = StandInSet(view, cancellationToken);
      return ordinals.Where(visible.Contains).Distinct().ToArray();
    }

    var resolved = await ResolveAsync((request ?? LibraryQueryRequest.Library) with { IncludeOutOfSight = false, Counts = Array.Empty<FacetCountRequest>() }, cancellationToken).ConfigureAwait(false);
    var activeView = resolved.Query.FileSort is { } fileSort
        ? await feed.EnsureFileSortAsync(fileSort, cancellationToken).ConfigureAwait(false)
        : view;
    var result = new LibraryQueryEngine(activeView.Index).Query(resolved.Query with { Stacks = StackLevel.Photos }, null, cancellationToken);
    return resolved.Grouping is "date" or "match" or "none" ? result.Members : FirstOccurrences(result.Members, activeView.Index.WordCount);
  }

  /// <summary>The representatives of a list: picked from an even sample of at most 400, in the list's own order.</summary>
  private IReadOnlyList<(string MinnexItemId, int Ordinal, double PickScore)> Pick(SqliteConnection connection, LibraryView view, int[] ordered, int count, CancellationToken cancellationToken)
  {
    var sample = ordered.Length <= RepresentativeSample
        ? ordered
        : Enumerable.Range(0, RepresentativeSample).Select(step => ordered[(int)((long)step * ordered.Length / RepresentativeSample)]).ToArray();
    var (candidates, items) = Candidates(connection, view, sample, cancellationToken);
    var byId = items.ToDictionary(item => item.MinnexItemId, item => item.Ordinal, StringComparer.Ordinal);
    return Representatives.Of(candidates, count).Select(pick => (pick.MinnexItemId, byId[pick.MinnexItemId], pick.PickScore)).ToArray();
  }

  /// <summary>
  /// library.counts: the cascading counts of a view query without its grid index, for the filter panel's
  /// base counts (the scope with nothing chosen) and for a dimension the user opens. The result is
  /// counted, never ordered.
  /// </summary>
  public async Task<JsonObject> CountsAsync(LibraryQueryRequest request, CancellationToken cancellationToken)
  {
    await feed.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
    var resolved = await ResolveAsync(request, cancellationToken).ConfigureAwait(false);
    var counted = new LibraryQueryEngine(feed.View.Index).Evaluate(resolved.Query, request.Counts.Count > 0 ? request.Counts : null, cancellationToken);
    return new JsonObject
    {
      ["version"] = counted.Version,
      ["itemCount"] = counted.ItemCount,
      ["counts"] = LibraryGridIndex.CountsJson(counted.Counts),
    };
  }

  /// <summary>
  /// timeline.chapters: the chapters of a view in display order, from the day summaries, with the
  /// day captions of the open chapters (the Days and Chapters layouts), as JSON. A page asks for the
  /// same chapters many times: an answer is kept while the library view, the timeline index and the shown
  /// trips are the same, for a request that <paramref name="requestKey"/> names (none keeps nothing).
  /// </summary>
  public async Task<string> ChaptersAsync(LibraryQueryRequest request, Stories.TimelineChapters chapters, Stories.TimelineChapterOptions options, string? requestKey, CancellationToken cancellationToken)
  {
    await feed.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
    var view = feed.View;
    var version = view.Index.Version;
    var timeline = chapters.Current(cancellationToken);
    var trips = chapters.ShownTrips();
    // A scope or search that the library view does not hold (an album's photos, a map box, a work's photos, a search)
    // can change without the view, so its chapters are not kept.
    var scope = request.Scope;
    var keep = requestKey is not null && scope.AlbumId is null && scope.MapBox is null && scope.WorkId is null && scope.PlaceId is null && !scope.NameRegionsWithoutFace && request.Search is null && request.ColorMatch is null && request.Distance is null;
    if (keep)
    {
      lock (chaptersGate)
      {
        for (var node = chapterAnswers.First; node is not null; node = node.Next)
        {
          if (node.Value.Version == version && node.Value.IndexKey == timeline.VersionKey && ReferenceEquals(node.Value.Trips, trips) && node.Value.RequestKey == requestKey)
          {
            chapterAnswers.Remove(node);
            chapterAnswers.AddFirst(node);
            return node.Value.Json;
          }
        }
      }
    }

    var resolved = await ResolveAsync(request with { Counts = Array.Empty<FacetCountRequest>() }, cancellationToken).ConfigureAwait(false);
    if (resolved.Query.FileSort is { } fileSort)
    {
      view = await feed.EnsureFileSortAsync(fileSort, cancellationToken).ConfigureAwait(false);
    }

    var result = new LibraryQueryEngine(view.Index).Query(resolved.Query, null, cancellationToken);
    var json = chapters.Query(timeline, result.Members, request.Stacks != StackLevel.Photos ? result.TileStarts : null, options, cancellationToken);
    json["version"] = result.Version;
    var text = json.ToJsonString();
    if (keep && result.Version == version)
    {
      lock (chaptersGate)
      {
        chapterAnswers.AddFirst((version, timeline.VersionKey, trips, requestKey!, text));
        while (chapterAnswers.Count > KeptChapterAnswers)
        {
          chapterAnswers.RemoveLast();
        }
      }
    }

    return text;
  }

  public async Task<JsonObject> SegmentsAsync(LibraryQueryRequest request, string grouping, CancellationToken cancellationToken)
  {
    await feed.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
    var resolved = await ResolveAsync(request with { Counts = Array.Empty<FacetCountRequest>() }, cancellationToken).ConfigureAwait(false);
    var view = resolved.Query.FileSort is { } fileSort
        ? await feed.EnsureFileSortAsync(fileSort, cancellationToken).ConfigureAwait(false)
        : feed.View;
    var result = new LibraryQueryEngine(view.Index).Query(resolved.Query, null, cancellationToken);
    var (sections, level) = LibraryGridIndex.SectionsOf(view, result, new GridIndexContext(resolved.Grouping, Array.Empty<bool>(), resolved.Search));
    var name = grouping switch
    {
      "year" => "years",
      "month" => "months",
      "day" => "days",
      _ => level,
    };
    var list = sections[name];
    sections.Remove(name);
    return new JsonObject
    {
      ["grouping"] = grouping,
      ["queryGrouping"] = resolved.Grouping,
      ["version"] = result.Version,
      ["itemCount"] = result.ItemCount,
      ["tileCount"] = result.TileCount,
      ["firstDate"] = result.FirstDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
      ["lastDate"] = result.LastDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
      ["segments"] = list ?? new JsonArray(),
    };
  }

  /// <summary>The members in their order with each minnex item at its first place only.</summary>
  private static int[] FirstOccurrences(int[] members, int wordCount)
  {
    var seen = new DenseOrdinalSet(wordCount);
    var kept = new List<int>(members.Length);
    foreach (var ordinal in members)
    {
      if (!seen.Contains(ordinal))
      {
        seen.Add(ordinal);
        kept.Add(ordinal);
      }
    }

    return kept.ToArray();
  }

  /// <summary>The candidates of representatives: pick scores, near-duplicate groups and assessment from the sources.</summary>
  private (List<PickCandidate> Candidates, FacetItem[] Items) Candidates(SqliteConnection connection, LibraryView view, IReadOnlyList<int> sample, CancellationToken cancellationToken)
  {
    var ids = new Dictionary<int, string>(sample.Count);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT m.ordinal, m.id FROM json_each($ordinals) AS wanted JOIN minnex_items AS m ON m.ordinal = wanted.value;";
      command.Parameters.AddWithValue("$ordinals", JsonSerializer.Serialize(sample));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        ids[reader.GetInt32(0)] = reader.GetString(1);
      }
    }

    var items = sample.Where(ids.ContainsKey).Select(ordinal => new FacetItem(ids[ordinal], ordinal)).ToArray();
    var inputs = new RepresentativeInput[items.Length];
    foreach (var source in representativeSources)
    {
      source.Fill(connection, items, inputs, cancellationToken);
    }

    var candidates = new List<PickCandidate>(items.Length);
    for (var position = 0; position < items.Length; position++)
    {
      var flags = view.Rows.FlagsOf(items[position].Ordinal);
      var video = (flags & TileFlags.Video) != 0;
      var score = inputs[position].PickScore ?? PickScores.Of(new PickScoreInputs(null, null, null, null, null, 0, video));
      // Without a source that says whether the item is assessed, a tile drawn blurred (a flagged item, or one without an assessment) is no pick.
      var assessed = inputs[position].Assessed ?? (flags & TileFlags.Blurred) == 0;
      candidates.Add(new PickCandidate(items[position].MinnexItemId, score, inputs[position].NearDuplicateGroup, Veiled: false, assessed));
    }

    return (candidates, items);
  }

  /// <summary>The filter rows of the library view.</summary>
  public FacetIndex ViewIndex => feed.View.Index;

  /// <summary>
  /// The minnex item ordinals of a view query's result in display order, for the maps. A map pans and
  /// zooms over the same view, so the last two results are kept while the library view is the same.
  /// </summary>
  public Task<IReadOnlyList<int>> ResultOrdinalsAsync(JsonElement query, CancellationToken cancellationToken) =>
      ResultOrdinalsAsync(query, new HashSet<string>(StringComparer.Ordinal), cancellationToken);

  /// <summary>The same, with the default exclusions of these dimensions lifted (<see cref="LibraryQuery.LiftedDefaults"/>).</summary>
  public async Task<IReadOnlyList<int>> ResultOrdinalsAsync(JsonElement query, IReadOnlySet<string> liftedDefaults, CancellationToken cancellationToken)
  {
    await feed.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
    var request = LibraryQueryRequest.Parse(query, "query") with { Counts = Array.Empty<FacetCountRequest>(), LiftedDefaults = liftedDefaults };
    var index = feed.View.Index;
    var version = index.Version;
    // What the library view does not hold (an album's photos, a map box, a work's photos, a search) can change without it.
    var keep = request.Scope.AlbumId is null && request.Scope.MapBox is null && request.Scope.WorkId is null && request.Scope.PlaceId is null && !request.Scope.NameRegionsWithoutFace && request.Search is null && request.ColorMatch is null && request.Distance is null;
    var key = !keep ? null
        : liftedDefaults.Count == 0 ? query.GetRawText()
        : $"{query.GetRawText()}\nlifted:{string.Join(",", liftedDefaults.Order(StringComparer.Ordinal))}";
    lock (resultsGate)
    {
      foreach (var kept in keptResults)
      {
        if (key is not null && ReferenceEquals(kept.Index, index) && kept.Version == version && kept.Key == key)
        {
          return kept.Members;
        }
      }
    }

    var resolved = await ResolveAsync(request, cancellationToken).ConfigureAwait(false);
    if (resolved.Query.FileSort is { } fileSort)
    {
      index = (await feed.EnsureFileSortAsync(fileSort, cancellationToken).ConfigureAwait(false)).Index;
      version = index.Version;
    }

    var result = new LibraryQueryEngine(index).Query(resolved.Query, null, cancellationToken);
    if (key is not null && result.Version == version)
    {
      lock (resultsGate)
      {
        keptResults.Insert(0, (index, version, key, result.Members));
        if (keptResults.Count > 2)
        {
          keptResults.RemoveAt(keptResults.Count - 1);
        }
      }
    }

    return result.Members;
  }

  /// <summary>
  /// albums.list: the album folders and the albums in their order, each album with what it keeps (a
  /// smart album its selections, a fixed album its minnex items) and how many minnex items it shows now.
  /// The list is kept as JSON until the library view or the user's intent changes.
  /// </summary>
  public async Task<string> AlbumsAsync(CancellationToken cancellationToken)
  {
    await feed.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
    var index = feed.View.Index;
    var version = index.Version;
    var folders = new JsonArray();
    var albums = new JsonArray();
    var ids = new List<string>();
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      long intents;
      IReadOnlyList<string> removableImportedIds;
      int modifiedImportedCount;
      var distanceLookups = new List<(JsonObject AlbumJson, string RawDistance)>();
      using (PipelineSqlite.ReadSnapshot(connection))
      {
        using (var command = connection.CreateCommand())
        {
          command.CommandText = "SELECT COALESCE((SELECT MAX(rowid) FROM intent_changes), 0);";
          intents = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        lock (albumsGate)
        {
          if (albumsCache is { } cached && ReferenceEquals(cached.Index, index) && cached.Version == version && cached.Intents == intents)
          {
            return cached.Json;
          }
        }

        using (var sqlContext = new IntentSqlContext(connection))
        {
          (removableImportedIds, modifiedImportedCount) = ImportedAlbums.InspectImportedAlbums(sqlContext);
        }

        var removableSet = removableImportedIds.ToHashSet(StringComparer.Ordinal);
        using (var command = connection.CreateCommand())
        {
          command.CommandText = "SELECT id, name, CASE WHEN parent_id IN (SELECT id FROM album_folders WHERE state = 'active') THEN parent_id END, position, source FROM album_folders WHERE state = 'active' ORDER BY position, created_at, id;";
          using var reader = command.ExecuteReader();
          while (reader.Read())
          {
            folders.Add(new JsonObject
            {
              ["id"] = reader.GetString(0),
              ["name"] = reader.IsDBNull(1) ? null : reader.GetString(1),
              ["parentId"] = reader.IsDBNull(2) ? null : reader.GetString(2),
              ["position"] = reader.IsDBNull(3) ? 0 : reader.GetInt32(3),
              ["source"] = reader.IsDBNull(4) ? null : reader.GetString(4),
            });
          }
        }

        using (var command = connection.CreateCommand())
        {
          command.CommandText = "SELECT id, name, CASE WHEN folder_id IN (SELECT id FROM album_folders WHERE state = 'active') THEN folder_id END, position, kind, query, distance, group_by, layout, sort, created_at, updated_at, source, sort_direction FROM albums WHERE state = 'active' ORDER BY position, created_at, id;";
          using var reader = command.ExecuteReader();
          while (reader.Read())
          {
            var albumId = reader.GetString(0);
            var source = reader.IsDBNull(12) ? null : reader.GetString(12);
            ids.Add(albumId);
            var albumJson = new JsonObject
            {
              ["id"] = albumId,
              ["name"] = reader.IsDBNull(1) ? null : reader.GetString(1),
              ["folderId"] = reader.IsDBNull(2) ? null : reader.GetString(2),
              ["position"] = reader.IsDBNull(3) ? 0 : reader.GetInt32(3),
              ["kind"] = reader.IsDBNull(4) ? null : reader.GetString(4),
              ["selections"] = reader.IsDBNull(5) ? null : JsonNode.Parse(reader.GetString(5)),
              ["distance"] = null,
              ["groupBy"] = reader.IsDBNull(7) ? null : reader.GetString(7),
              ["layout"] = reader.IsDBNull(8) ? null : reader.GetString(8),
              ["sort"] = reader.IsDBNull(9) ? null : reader.GetString(9),
              ["direction"] = reader.IsDBNull(13) ? null : reader.GetString(13),
              ["createdAt"] = reader.GetString(10),
              ["updatedAt"] = reader.GetString(11),
              ["source"] = source,
            };
            if (!reader.IsDBNull(6))
            {
              distanceLookups.Add((albumJson, reader.GetString(6)));
            }

            if (source is not null)
            {
              albumJson["removable"] = removableSet.Contains(albumId);
            }

            albums.Add(albumJson);
          }
        }
      }

      foreach (var (albumJson, rawDistance) in distanceLookups)
      {
        albumJson["distance"] = ResolveAlbumDistanceJson(connection, rawDistance);
      }

      // The count is the one the album shows when it is opened: the same view query, scoped to the album, counted without ordering.
      var engine = new LibraryQueryEngine(index);
      for (var position = 0; position < ids.Count; position++)
      {
        cancellationToken.ThrowIfCancellationRequested();
        var request = LibraryQueryRequest.Library with { Scope = LibraryScopeRequest.Library with { AlbumId = ids[position] } };
        var resolved = await ResolveAsync(request, cancellationToken).ConfigureAwait(false);
        albums[position]!["itemCount"] = engine.Evaluate(resolved.Query, null, cancellationToken).ItemCount;
      }

      var json = new JsonObject
      {
        ["version"] = version,
        ["maxFolderDepth"] = IntentAlbumCommands.MaxFolderDepth,
        ["importedRemovableCount"] = removableImportedIds.Count,
        ["importedModifiedCount"] = modifiedImportedCount,
        ["folders"] = folders,
        ["albums"] = albums,
      }.ToJsonString();
      if (index.Version == version)
      {
        lock (albumsGate)
        {
          albumsCache = (index, version, intents, json);
        }
      }

      return json;
    }
  }

  /// <summary>Whether an album is a smart album whose own selections choose values in this dimension.</summary>
  public bool AlbumChooses(string albumId, string dimension)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    return SmartAlbumSelections(connection, albumId) is { } selections
        && selections.TryGetValue(dimension, out var selection) && !selection.IsEmpty;
  }

  /// <summary>The minnex items of an album: a fixed album's minnex items, or what a smart album's selections and distance find.</summary>
  /// <param name="liftedDefaults">The dimensions whose default exclusions a smart album's selections are found without.</param>
  private async Task<OrdinalBitmap> AlbumSetAsync(string albumId, IReadOnlySet<string> liftedDefaults, CancellationToken cancellationToken)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    if (SmartAlbumFilters(connection, albumId) is { } smart)
    {
      OrdinalBitmap? distanceMatches = null;
      if (smart.Distance is { } distance)
      {
        var resolvedId = MinnexItems.ResolveId(connection, distance.MinnexItemId);
        if (resolvedId is null)
        {
          return new OrdinalBitmap();
        }

        try
        {
          var evaluated = await LibraryDistanceEvaluator.EvaluateAsync(
              databasePath,
              feed.View,
              copyDescriptors,
              mapPoints,
              distance with { MinnexItemId = resolvedId },
              cancellationToken).ConfigureAwait(false);
          distanceMatches = evaluated.Matches;
        }
        catch (LibraryQueryUnavailableException)
        {
          return new OrdinalBitmap();
        }
        catch (LibraryQueryValidationException)
        {
          return new OrdinalBitmap();
        }
      }

      var scope = distanceMatches is null ? LibraryScope.Library : new LibraryScope { Sets = new[] { distanceMatches } };
      return new LibraryQueryEngine(feed.View.Index).ResultSet(
          new LibraryQuery { Selections = smart.Selections, Scope = scope, LiftedDefaults = liftedDefaults },
          cancellationToken);
    }

    using var items = connection.CreateCommand();
    items.CommandText = """
        SELECT m.ordinal
        FROM album_items AS item
        JOIN minnex_items AS m ON m.id = COALESCE((SELECT alias.minnex_item_id FROM minnex_item_aliases AS alias WHERE alias.alias_id = item.minnex_item_id), item.minnex_item_id)
        WHERE item.album_id = $id;
        """;
    items.Parameters.AddWithValue("$id", albumId);
    var ordinals = new List<int>();
    using (var reader = items.ExecuteReader())
    {
      while (reader.Read())
      {
        ordinals.Add(reader.GetInt32(0));
      }
    }

    return OrdinalBitmap.FromUnsorted(ordinals);
  }

  /// <summary>
  /// The selections of a smart album, an empty set when it keeps none; null for a fixed album. Refused with the field
  /// <c>scope.albumId</c> when no active album has the id.
  /// </summary>
  private static IReadOnlyDictionary<string, FacetSelection>? SmartAlbumSelections(SqliteConnection connection, string albumId) =>
      SmartAlbumFilters(connection, albumId)?.Selections;

  private static (IReadOnlyDictionary<string, FacetSelection> Selections, LibraryDistanceRequest? Distance)? SmartAlbumFilters(SqliteConnection connection, string albumId)
  {
    string? kind;
    string? queryJson;
    string? distanceJson;
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT kind, query, distance FROM albums WHERE id = $id AND state = 'active';";
      command.Parameters.AddWithValue("$id", albumId);
      using var reader = command.ExecuteReader();
      if (!reader.Read())
      {
        throw new LibraryQueryValidationException("scope.albumId", $"Album '{albumId}' was not found.");
      }

      kind = reader.IsDBNull(0) ? null : reader.GetString(0);
      queryJson = reader.IsDBNull(1) ? null : reader.GetString(1);
      distanceJson = reader.IsDBNull(2) ? null : reader.GetString(2);
    }

    if (kind != "smart")
    {
      return null;
    }

    IReadOnlyDictionary<string, FacetSelection> selections;
    if (queryJson is null)
    {
      selections = new Dictionary<string, FacetSelection>(StringComparer.Ordinal);
    }
    else
    {
      // A smart album keeps its selections as { dimension: { selected: [{ id, label }], excluded: [...] } }.
      using var document = JsonDocument.Parse($"{{\"selections\":{queryJson}}}");
      selections = LibraryQueryRequest.Parse(document.RootElement, "album").Selections;
    }

    LibraryDistanceRequest? distance = null;
    if (distanceJson is not null)
    {
      using var distanceDocument = JsonDocument.Parse(distanceJson);
      distance = LibraryQueryRequest.ParseDistance(distanceDocument.RootElement, "album.distance");
    }

    return (selections, distance);
  }

  /// <summary>Resolves a smart album's saved distance anchor id through aliases so reopen uses the surviving photo.</summary>
  private static JsonNode? ResolveAlbumDistanceJson(SqliteConnection connection, string distanceJson)
  {
    var node = JsonNode.Parse(distanceJson);
    if (node is JsonObject obj && obj["minnexItemId"]?.GetValue<string>() is { } id)
    {
      var resolved = MinnexItems.ResolveId(connection, id);
      if (resolved is not null)
      {
        obj["minnexItemId"] = resolved;
      }
    }

    return node;
  }

  /// <summary>The ordinals of minnex item ids in the order given, aliases resolved; unknown ids are passed over.</summary>
  public IReadOnlyList<int> OrdinalsInOrder(IReadOnlyList<string> minnexItemIds)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT m.ordinal
        FROM json_each($ids) AS wanted
        JOIN minnex_items AS m ON m.id = COALESCE((SELECT alias.minnex_item_id FROM minnex_item_aliases AS alias WHERE alias.alias_id = wanted.value), wanted.value)
        ORDER BY wanted.key;
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    var ordinals = new List<int>(minnexItemIds.Count);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ordinals.Add(reader.GetInt32(0));
    }

    return ordinals;
  }

  /// <summary>
  /// Returns the cached life-stage ordinal bitmap for one person, recomputing once per facet-index/intent generation
  /// inside a single read snapshot so <c>QueryAsync</c>, <c>CountsAsync</c>, and <c>PicksAsync</c> do not re-scan SQLite.
  /// </summary>
  private OrdinalBitmap PersonStageSet(string personId, string stage, CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    var view = feed.View;
    var index = view.Index;
    var version = index.Version;
    Dictionary<string, OrdinalBitmap> stages;
    long intents;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    using (PipelineSqlite.ReadSnapshot(connection))
    {
      using (var intentCmd = connection.CreateCommand())
      {
        intentCmd.CommandText = "SELECT COALESCE((SELECT MAX(rowid) FROM intent_changes), 0);";
        intents = Convert.ToInt64(intentCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
      }

      lock (personStagesGate)
      {
        for (var node = personStagesCache.First; node is not null; node = node.Next)
        {
          var entry = node.Value;
          if (ReferenceEquals(entry.Index, index) && entry.Version == version && entry.Intents == intents && string.Equals(entry.PersonId, personId, StringComparison.Ordinal))
          {
            personStagesCache.Remove(node);
            personStagesCache.AddFirst(node);
            return entry.Stages.TryGetValue(stage, out var cachedSet) ? cachedSet : new OrdinalBitmap();
          }
        }
      }

      stages = FaceLifeStages.ReadPersonStageOrdinals(connection, personId, cancellationToken);
    }

    if (index.Version == version)
    {
      lock (personStagesGate)
      {
        for (var node = personStagesCache.First; node is not null;)
        {
          var next = node.Next;
          if (!ReferenceEquals(node.Value.Index, index) || node.Value.Version != version || node.Value.Intents != intents || string.Equals(node.Value.PersonId, personId, StringComparison.Ordinal))
          {
            personStagesCache.Remove(node);
          }

          node = next;
        }

        personStagesCache.AddFirst((index, version, intents, personId, stages));
        while (personStagesCache.Count > KeptPersonStageMaps)
        {
          personStagesCache.RemoveLast();
        }
      }
    }

    return stages.TryGetValue(stage, out var set) ? set : new OrdinalBitmap();
  }

  /// <summary>Indexed SQL resolving active items placed at a place or any of its descendants (<c>context_only = 0</c>).</summary>
  internal const string PlaceSubtreeSql = """
      WITH RECURSIVE descendants(id) AS (
          SELECT $placeId
          UNION
          SELECT p.id
          FROM descendants AS d
          CROSS JOIN places AS p INDEXED BY idx_places_parent ON p.parent_id = d.id
      )
      SELECT m.ordinal
      FROM descendants AS d
      CROSS JOIN item_places AS ip INDEXED BY idx_item_places_place ON ip.place_id = d.id AND ip.context_only = 0
      CROSS JOIN minnex_items AS m ON m.id = ip.minnex_item_id AND m.state = 'active';
      """;

  private OrdinalBitmap PlaceSubtreeSet(string placeId, CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    var view = feed.View;
    var index = view.Index;
    var version = index.Version;
    long intents;
    OrdinalBitmap set;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    using (PipelineSqlite.ReadSnapshot(connection))
    {
      using (var intentCmd = connection.CreateCommand())
      {
        intentCmd.CommandText = "SELECT COALESCE((SELECT MAX(rowid) FROM intent_changes), 0);";
        intents = Convert.ToInt64(intentCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
      }

      lock (placeSubtreeGate)
      {
        for (var node = placeSubtreeCache.First; node is not null; node = node.Next)
        {
          var entry = node.Value;
          if (ReferenceEquals(entry.Index, index) && entry.Version == version && entry.Intents == intents && string.Equals(entry.PlaceId, placeId, StringComparison.Ordinal))
          {
            placeSubtreeCache.Remove(node);
            placeSubtreeCache.AddFirst(node);
            return entry.Set;
          }
        }
      }

      using (var check = connection.CreateCommand())
      {
        check.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('places', 'item_places');";
        if (check.ExecuteScalar() is not long count || count != 2)
        {
          return new OrdinalBitmap();
        }
      }

      var ordinals = new List<int>();
      using var command = connection.CreateCommand();
      command.CommandText = PlaceSubtreeSql;
      command.Parameters.AddWithValue("$placeId", placeId);
      using var reg = cancellationToken.Register(() =>
      {
        try
        {
          command.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
      });
      try
      {
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          cancellationToken.ThrowIfCancellationRequested();
          ordinals.Add(reader.GetInt32(0));
        }
      }
      catch (SqliteException) when (cancellationToken.IsCancellationRequested)
      {
        cancellationToken.ThrowIfCancellationRequested();
        throw;
      }

      set = OrdinalBitmap.FromUnsorted(ordinals);
    }

    if (index.Version == version)
    {
      lock (placeSubtreeGate)
      {
        for (var node = placeSubtreeCache.First; node is not null;)
        {
          var next = node.Next;
          if (!ReferenceEquals(node.Value.Index, index) || node.Value.Version != version || node.Value.Intents != intents || string.Equals(node.Value.PlaceId, placeId, StringComparison.Ordinal))
          {
            placeSubtreeCache.Remove(node);
          }

          node = next;
        }

        placeSubtreeCache.AddFirst((index, version, intents, placeId, set));
        while (placeSubtreeCache.Count > KeptPlaceSubtrees)
        {
          placeSubtreeCache.RemoveLast();
        }
      }
    }

    return set;
  }

  /// <summary>The ordinals of minnex item ids, aliases resolved; unknown ids name nothing.</summary>
  private OrdinalBitmap OrdinalsOf(IReadOnlyList<string> minnexItemIds)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT m.ordinal
        FROM json_each($ids) AS wanted
        JOIN minnex_items AS m ON m.id = COALESCE((SELECT alias.minnex_item_id FROM minnex_item_aliases AS alias WHERE alias.alias_id = wanted.value), wanted.value);
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    var ordinals = new List<int>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ordinals.Add(reader.GetInt32(0));
    }

    return OrdinalBitmap.FromUnsorted(ordinals);
  }

  private OrdinalBitmap NameRegionsWithoutFaceSet()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    if (!TileParts.Has(connection, "item_people"))
    {
      return OrdinalBitmap.FromUnsorted(Array.Empty<int>());
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT m.ordinal
        FROM minnex_items AS m
        WHERE m.state = 'active'
          AND EXISTS (SELECT 1 FROM item_people AS p WHERE p.minnex_item_id = m.id AND p.unmatched_region = 1);
        """;
    var ordinals = new List<int>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ordinals.Add(reader.GetInt32(0));
    }

    return OrdinalBitmap.FromUnsorted(ordinals);
  }

  /// <summary>Invalidates cached source-folder connectivity probes after source folders change.</summary>
  internal void InvalidateConnectedSourceFolders()
  {
    lock (connectedFoldersGate)
    {
      connectedFoldersCache = null;
      connectedFoldersCheckedAt = 0;
    }
  }

  /// <summary>Per source folder number of the list rows, whether the folder is connected on this host now.</summary>
  private IReadOnlyList<bool> ConnectedSourceFolders(LibraryView view) =>
      ConnectedSourceFolders(connection: null, view);

  private IReadOnlyList<bool> ConnectedSourceFolders(SqliteConnection? connection, LibraryView view)
  {
    var folders = view.Rows.SourceFolders;
    var connected = new bool[folders.Count + 1];
    if (folders.Count == 0)
    {
      return connected;
    }

    var now = Environment.TickCount64;
    Dictionary<string, bool>? cached = null;
    var refreshInBackground = false;
    lock (connectedFoldersGate)
    {
      if (connectedFoldersCache is { } known && AllFoldersPresent(known, folders))
      {
        cached = known;
        if (now - connectedFoldersCheckedAt >= ConnectedFoldersTtlMs && !connectedFoldersRefreshing)
        {
          connectedFoldersRefreshing = true;
          refreshInBackground = true;
        }
      }
    }

    if (cached is not null)
    {
      if (refreshInBackground)
      {
        _ = Task.Run(() =>
        {
          using var _ = PipelineSqlite.BeginBackgroundScope();
          RefreshConnectedSourceFoldersInBackground();
        }, CancellationToken.None);
      }

      return MapConnectedFolders(folders, cached);
    }

    var fresh = ProbeConnectedSourceFolders(connection);
    lock (connectedFoldersGate)
    {
      connectedFoldersCache = fresh;
      connectedFoldersCheckedAt = Environment.TickCount64;
    }

    return MapConnectedFolders(folders, fresh);
  }

  private void RefreshConnectedSourceFoldersInBackground()
  {
    try
    {
      var fresh = ProbeConnectedSourceFolders(connection: null);
      lock (connectedFoldersGate)
      {
        connectedFoldersCache = fresh;
        connectedFoldersCheckedAt = Environment.TickCount64;
      }
    }
    catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
    {
      // Keep the last known connectivity snapshot and retry after the next TTL window.
    }
    finally
    {
      lock (connectedFoldersGate)
      {
        connectedFoldersRefreshing = false;
      }
    }
  }

  private Dictionary<string, bool> ProbeConnectedSourceFolders(SqliteConnection? connection)
  {
    SqliteConnection? owned = null;
    try
    {
      var active = connection ?? (owned = PipelineSqlite.OpenRead(databasePath));
      var locations = SourceFolders.ListLocations(active, LibraryHost.Id);
      var result = new Dictionary<string, bool>(locations.Count, StringComparer.Ordinal);
      foreach (var (folderId, location) in locations)
      {
        result[folderId] = SourceFolders.ConnectionOf(location) == SourceFolderConnection.Connected;
      }

      return result;
    }
    finally
    {
      owned?.Dispose();
    }
  }

  private static bool AllFoldersPresent(Dictionary<string, bool> cached, IReadOnlyList<string> folders)
  {
    for (var index = 0; index < folders.Count; index++)
    {
      if (!cached.ContainsKey(folders[index]))
      {
        return false;
      }
    }

    return true;
  }

  private static IReadOnlyList<bool> MapConnectedFolders(IReadOnlyList<string> folders, Dictionary<string, bool> lookup)
  {
    var connected = new bool[folders.Count + 1];
    for (var index = 0; index < folders.Count; index++)
    {
      connected[index + 1] = lookup.TryGetValue(folders[index], out var isConnected) && isConnected;
    }

    return connected;
  }

  /// <summary>
  /// The filter panel's order of the dimensions (engine contract 3.5, 02 section 2.2.6); a
  /// dimension it does not name follows them in the order it was registered.
  /// </summary>
  private static readonly string[] PanelDimensions =
  {
    "date", "day", "place", "home", "person", "age", "pet", "source", "event", "trip", "workout", "ai", "keywords", "content", "theme",
    "color", "hue", "tone", "weather", "sun", "folder", "import", "capture", "camera", "origin", "file", "detail", "apple",
    "quality", "sensitive", "export", "tidy",
  };

  private static int PanelOrder(string key)
  {
    var position = Array.IndexOf(PanelDimensions, key);
    return position < 0 ? PanelDimensions.Length : position;
  }

  /// <summary>The nodes of a dimension in tree order, depth first. A hidden value and what lies under it are in no filter.</summary>
  private static List<FacetNodeInfo> Tree(FacetIndex index, string dimension)
  {
    var nodes = new List<FacetNodeInfo>();
    void Walk(string? parent)
    {
      foreach (var child in index.Children(dimension, parent).Where(node => (node.Flags & FacetNodeFlags.Hidden) == 0))
      {
        nodes.Add(child);
        if (child.HasChildren)
        {
          Walk(child.Id);
        }
      }
    }

    Walk(null);
    return nodes;
  }

  private static JsonObject RoughJson(string key)
  {
    var (shortLabel, longLabel) = EffectiveCaptureTime.LabelsOf(key);
    return new JsonObject { ["key"] = key, ["short"] = shortLabel, ["long"] = longLabel };
  }

  private void End(string key, CancellationTokenSource source)
  {
    surfaces.TryRemove(new KeyValuePair<string, CancellationTokenSource>(key, source));
    source.Dispose();
  }

  /// <summary>One dimension's tree as the dimensions answer writes it, kept until the tree changes.</summary>
  private sealed record DimensionPart(FacetIndex Index, long TreeStamp, long Stamp, byte[] Nodes, bool HasMissingValue);

  private void PrimeThumbnailCache(SqliteConnection connection, IReadOnlyCollection<TileRecord> records, IReadOnlySet<string> keptOut, long cacheGeneration, CancellationToken cancellationToken)
  {
    var byRevision = new Dictionary<string, List<(string MinnexItemId, string Version, int QuarterTurns)>>(records.Count, StringComparer.Ordinal);
    foreach (var record in records)
    {
      if (!record.Active || record.ShownRevisionId is null || record.TierVersion is null || keptOut.Contains(record.MinnexItemId))
      {
        continue;
      }

      var version = ThumbnailServingCache.BuildVersion(record.TierVersion, record.QuarterTurns);
      if (version is null)
      {
        continue;
      }

      if (!byRevision.TryGetValue(record.ShownRevisionId, out var targets))
      {
        targets = new List<(string, string, int)>(1);
        byRevision[record.ShownRevisionId] = targets;
      }

      targets.Add((record.MinnexItemId, version, record.QuarterTurns));
    }

    if (byRevision.Count == 0)
    {
      return;
    }

    var tiersByRevision = new Dictionary<string, List<ThumbnailTierRoute>>(byRevision.Count, StringComparer.Ordinal);
    using (var command = connection.CreateCommand())
    {
      // CROSS JOIN forces json_each($revisions) as the outer loop so SQLite always seeks thumbnail_artifacts
      // via UNIQUE(revision_id, size_tier) instead of scanning idx_thumbs_tier across the whole library.
      command.CommandText = """
          SELECT tier.revision_id, tier.size_tier, tier.file_path, tier.format, tier.content_sha256
          FROM json_each($revisions) AS wanted
          CROSS JOIN thumbnail_artifacts AS tier ON tier.revision_id = wanted.value AND tier.size_tier IN ('small', 'medium', 'large');
          """;
      command.Parameters.AddWithValue("$revisions", JsonSerializer.Serialize(byRevision.Keys));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        cancellationToken.ThrowIfCancellationRequested();
        var revisionId = reader.GetString(0);
        if (!tiersByRevision.TryGetValue(revisionId, out var list))
        {
          list = new List<ThumbnailTierRoute>(3);
          tiersByRevision[revisionId] = list;
        }

        list.Add(new ThumbnailTierRoute(
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4)));
      }
    }

    var batch = new List<(string MinnexItemId, string Version, ThumbnailRouteEntry Entry)>(records.Count);
    foreach (var (revisionId, targets) in byRevision)
    {
      if (!tiersByRevision.TryGetValue(revisionId, out var tiers) || tiers.Count == 0)
      {
        continue;
      }

      foreach (var (minnexItemId, version, quarterTurns) in targets)
      {
        batch.Add((minnexItemId, version, ThumbnailRouteEntry.FromTiers(quarterTurns, tiers)));
      }
    }

    if (batch.Count > 0)
    {
      thumbnailCache!.SetBatchIfUnchanged(batch, cacheGeneration);
    }
  }

  private sealed record TileRecord(string MinnexItemId, string DisplayName, double? DurationSeconds, bool Active, string? TierVersion, string? FileFormat, int QuarterTurns, bool Excluded, bool Favorite, string? ShownRevisionId);

  /// <summary>A request's cancellation, which a newer request of the same route and surface triggers.</summary>
  internal sealed class SupersedingScope : IDisposable
  {
    private readonly LibraryQueries owner;
    private readonly string key;
    private readonly CancellationTokenSource source;

    public SupersedingScope(LibraryQueries owner, string key, CancellationTokenSource source)
    {
      this.owner = owner;
      this.key = key;
      this.source = source;
    }

    public CancellationToken Token => source.Token;

    public void Dispose() => owner.End(key, source);
  }
}
