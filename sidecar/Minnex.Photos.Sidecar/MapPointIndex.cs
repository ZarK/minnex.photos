using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The positions of every located minnex item, kept in memory in Web Mercator and sorted along a
/// Z-order curve, so a view clusters with one pass over the points and no sort: at each zoom step
/// the grid cells are runs of the curve. Own positions and inferred places (not those of saved
/// images) are kept apart. The stages that write places tell it which minnex items changed; it
/// patches itself on the next read without holding that read up for long, and builds itself in the
/// background when the library opens.
/// </summary>
internal sealed class MapPointIndex
{
  private const int FullRebuildShare = 20;

  /// <summary>The longest a read waits for changes to be taken in while an older index can answer it.</summary>
  private static readonly TimeSpan PatchWait = TimeSpan.FromMilliseconds(250);

  private readonly string databasePath;
  private readonly Action? beforePublish;
  private readonly TimeSpan patchWait;
  private readonly object gate = new();
  private readonly HashSet<string> changed = new(StringComparer.Ordinal);
  private Snapshot? snapshot;
  private Task<Snapshot?>? building;
  private long generation;

  public MapPointIndex(string databasePath)
      : this(databasePath, null, null)
  {
  }

  internal MapPointIndex(string databasePath, Action? beforePublish, TimeSpan? patchWait = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.beforePublish = beforePublish;
    this.patchWait = patchWait ?? PatchWait;
  }

  /// <summary>Starts building the index in the background, so the first map view does not wait for it.</summary>
  public void StartLoading() => _ = Task.Run(() =>
  {
    using var _ = PipelineSqlite.BeginBackgroundScope();
    try
    {
      Current();
    }
    catch (Exception ex) when (ex is SqliteException or InvalidOperationException or IOException)
    {
      Console.Error.WriteLine($"The map index could not be built: {ex.Message}");
    }
  });

  /// <summary>Clears the cached map points so the next read rebuilds from the database.</summary>
  public void Reset()
  {
    lock (gate)
    {
      generation++;
      changed.Clear();
      snapshot = null;
      building = null;
    }
  }

  /// <summary>The minnex items whose place changed; the next read takes them in.</summary>
  public void Changed(IEnumerable<string> minnexItemIds)
  {
    lock (gate)
    {
      foreach (var id in minnexItemIds)
      {
        changed.Add(id);
      }
    }
  }

  /// <summary>
  /// The index with every change so far. While changes are taken in, a read that has an older index
  /// waits a moment for them and then answers from the older one; only the first build is waited for.
  /// </summary>
  public Snapshot Current()
  {
    while (true)
    {
      Task<Snapshot?> build;
      Snapshot? held;
      long observedGeneration;
      lock (gate)
      {
        observedGeneration = generation;
        held = snapshot;
        if (held is not null && changed.Count == 0)
        {
          return held;
        }

        // A build that ended leaves its task here; the next changes need a new one.
        if (building is { IsCompleted: true })
        {
          building = null;
        }

        if (building is null)
        {
          var expectedGeneration = generation;
          building = Task.Run(() =>
          {
            using var _ = PipelineSqlite.BeginBackgroundScope();
            return Build(expectedGeneration);
          });
        }

        build = building;
      }

      if (held is null)
      {
        var built = build.GetAwaiter().GetResult();
        if (built is not null && IsCurrentGeneration(observedGeneration))
        {
          return built;
        }

        // A Reset invalidated the in-flight build; loop to read the fresh generation.
        continue;
      }

      try
      {
        if (!build.Wait(patchWait))
        {
          if (!IsCurrentGeneration(observedGeneration))
          {
            continue;
          }

          return held;
        }

        if (build.Result is { } built && IsCurrentGeneration(observedGeneration))
        {
          return built;
        }
      }
      catch (AggregateException)
      {
        if (!IsCurrentGeneration(observedGeneration))
        {
          continue;
        }

        // The changes wait for the next build; the older index still answers.
        return held;
      }
    }
  }

  private bool IsCurrentGeneration(long observedGeneration)
  {
    lock (gate)
    {
      return generation == observedGeneration;
    }
  }

  private Snapshot? Build(long expectedGeneration)
  {
    HashSet<string> ids;
    Snapshot? current;
    lock (gate)
    {
      if (generation != expectedGeneration)
      {
        return null;
      }

      ids = new HashSet<string>(changed, StringComparer.Ordinal);
      changed.Clear();
      current = snapshot;
    }

    try
    {
      using var connection = PipelineSqlite.OpenRead(databasePath);
      var next = current is null || ids.Count * FullRebuildShare > current.Count
          ? Snapshot.Load(connection)
          : current.Patch(connection, ids);
      beforePublish?.Invoke();
      lock (gate)
      {
        if (generation != expectedGeneration)
        {
          return null;
        }

        snapshot = next;
        return next;
      }
    }
    catch
    {
      // The changes wait for the next build unless a Reset superseded this generation.
      lock (gate)
      {
        if (generation == expectedGeneration)
        {
          foreach (var id in ids)
          {
            changed.Add(id);
          }
        }
      }

      throw;
    }
  }

  /// <summary>One immutable state of the index.</summary>
  internal sealed class Snapshot
  {
    public const byte OwnFlag = 1;
    public const byte InferredFlag = 2;

    private readonly ulong[] keys;
    private readonly int[] ordinals;
    private readonly uint[] xs;
    private readonly uint[] ys;
    private readonly byte[] flags;
    private readonly int[] places;
    private readonly float[] pickScores;
    private readonly bool[] photoLike;
    private readonly MapPlace[] placeTable;

    private Snapshot(
        ulong[] keys,
        int[] ordinals,
        uint[] xs,
        uint[] ys,
        byte[] flags,
        int[] places,
        float[] pickScores,
        bool[] photoLike,
        MapPlace[] placeTable)
    {
      this.keys = keys;
      this.ordinals = ordinals;
      this.xs = xs;
      this.ys = ys;
      this.flags = flags;
      this.places = places;
      this.pickScores = pickScores;
      this.photoLike = photoLike;
      this.placeTable = placeTable;
    }

    public int Count => keys.Length;

    /// <summary>
    /// The ordinals of the minnex items with a position inside a box of degrees; a box whose west lies
    /// east of its east crosses the date line. Positions found from the photos around an item count
    /// only when <paramref name="inferred"/> is set.
    /// </summary>
    public int[] OrdinalsIn(double south, double west, double north, double east, bool inferred)
    {
      var x0 = WebMercator.X(west);
      var x1 = WebMercator.X(east);
      var y0 = WebMercator.Y(north);
      var y1 = WebMercator.Y(south);
      var wraps = west > east;
      var wanted = (byte)(inferred ? OwnFlag | InferredFlag : OwnFlag);
      var found = new List<int>();
      for (var position = 0; position < ordinals.Length; position++)
      {
        if ((flags[position] & wanted) == 0 || ys[position] < y0 || ys[position] > y1)
        {
          continue;
        }

        var x = xs[position];
        if (wraps ? x >= x0 || x <= x1 : x >= x0 && x <= x1)
        {
          found.Add(ordinals[position]);
        }
      }

      return found.ToArray();
    }

    /// <summary>
    /// The ordinals of the minnex items whose own position lies within <paramref name="metres"/> (haversine great-circle
    /// distance, mean Earth radius 6,371,008.8 m) of (<paramref name="latitude"/>, <paramref name="longitude"/>).
    /// Inferred places are never included.
    /// </summary>
    public int[] OrdinalsWithin(double latitude, double longitude, double metres)
    {
      const double EarthRadiusMetres = 6_371_008.8;
      const double DegreesPerRadian = 180.0 / Math.PI;
      const double RadiansPerDegree = Math.PI / 180.0;
      const double BoxPaddingDegrees = 1e-4;

      if (!double.IsFinite(latitude) || latitude is < -90.0 or > 90.0
          || !double.IsFinite(longitude) || longitude is < -180.0 or > 180.0
          || !double.IsFinite(metres) || metres < 0.0)
      {
        return Array.Empty<int>();
      }

      var deltaLat = (metres / EarthRadiusMetres) * DegreesPerRadian;
      var south = Math.Max(-90.0, latitude - deltaLat - BoxPaddingDegrees);
      var north = Math.Min(90.0, latitude + deltaLat + BoxPaddingDegrees);
      var reachesPole = (latitude - deltaLat) <= -90.0 || (latitude + deltaLat) >= 90.0;
      var maxAbsLat = Math.Max(Math.Abs(south), Math.Abs(north));
      var cosMaxLat = Math.Cos(maxAbsLat * RadiansPerDegree);
      var allLongitudes = reachesPole || maxAbsLat >= 89.9999 || cosMaxLat <= 1e-12;

      uint x0 = 0;
      uint x1 = uint.MaxValue;
      var wraps = false;
      if (!allLongitudes)
      {
        var deltaLon = (deltaLat / cosMaxLat) + BoxPaddingDegrees;
        if (deltaLon >= 180.0)
        {
          allLongitudes = true;
        }
        else
        {
          var west = longitude - deltaLon;
          if (west < -180.0)
          {
            west += 360.0;
          }

          var east = longitude + deltaLon;
          if (east > 180.0)
          {
            east -= 360.0;
          }

          x0 = WebMercator.X(west);
          x1 = WebMercator.X(east);
          wraps = west > east;
        }
      }

      var y0 = WebMercator.Y(north);
      var y1 = WebMercator.Y(south);
      var centerX = WebMercator.X(longitude);
      var centerY = WebMercator.Y(latitude);
      var latRad = latitude * RadiansPerDegree;
      var cosLat = Math.Cos(latRad);
      var found = new List<int>();
      for (var position = 0; position < ordinals.Length; position++)
      {
        if ((flags[position] & OwnFlag) == 0 || ys[position] < y0 || ys[position] > y1)
        {
          continue;
        }

        var x = xs[position];
        if (!allLongitudes && (wraps ? x < x0 && x > x1 : x < x0 || x > x1))
        {
          continue;
        }

        if (x == centerX && ys[position] == centerY)
        {
          found.Add(ordinals[position]);
          continue;
        }

        var pointLat = WebMercator.Latitude(ys[position]);
        var pointLon = WebMercator.Longitude(x);
        var dLat = (pointLat - latitude) * RadiansPerDegree;
        var dLon = (pointLon - longitude) * RadiansPerDegree;
        var sinLat = Math.Sin(dLat * 0.5);
        var sinLon = Math.Sin(dLon * 0.5);
        var h = (sinLat * sinLat) + (cosLat * Math.Cos(pointLat * RadiansPerDegree) * sinLon * sinLon);
        var distance = 2.0 * EarthRadiusMetres * Math.Asin(Math.Min(1.0, Math.Sqrt(h)));
        if (distance <= metres)
        {
          found.Add(ordinals[position]);
        }
      }

      return found.ToArray();
    }

    public ReadOnlySpan<ulong> Keys => keys;

    public ReadOnlySpan<int> Ordinals => ordinals;

    public ReadOnlySpan<uint> Xs => xs;

    public ReadOnlySpan<uint> Ys => ys;

    public ReadOnlySpan<byte> Flags => flags;

    public ReadOnlySpan<int> Places => places;

    public ReadOnlySpan<float> PickScores => pickScores;

    public ReadOnlySpan<bool> PhotoLike => photoLike;

    public IReadOnlyList<MapPlace> PlaceTable => placeTable;

    /// <summary>A snapshot from points given directly, for measuring clustering without a library.</summary>
    internal static Snapshot From(IReadOnlyList<(int Ordinal, double Latitude, double Longitude, bool Inferred, string? PlaceId)> points, IReadOnlyList<MapPlace> placeTable)
    {
      var placeIndex = placeTable.Select((place, index) => (place.Id, index)).ToDictionary(entry => entry.Id, entry => entry.index, StringComparer.Ordinal);
      return Sorted(points.Select(point => new Point(point.Ordinal, point.Latitude, point.Longitude, point.Inferred ? InferredFlag : OwnFlag, point.PlaceId is { } id && placeIndex.TryGetValue(id, out var index) ? index : -1, (float)Minnex.Photos.Sidecar.PickScores.WithoutReadings, true)).ToArray(), [.. placeTable]);
    }

    /// <summary>A snapshot from points with explicit pick scores and photo-like flags, for unit tests.</summary>
    internal static Snapshot FromWithQuality(
        IReadOnlyList<(int Ordinal, double Latitude, double Longitude, bool Inferred, string? PlaceId, float PickScore, bool PhotoLike)> points,
        IReadOnlyList<MapPlace> placeTable)
    {
      var placeIndex = placeTable.Select((place, index) => (place.Id, index)).ToDictionary(entry => entry.Id, entry => entry.index, StringComparer.Ordinal);
      return Sorted(points.Select(point => new Point(point.Ordinal, point.Latitude, point.Longitude, point.Inferred ? InferredFlag : OwnFlag, point.PlaceId is { } id && placeIndex.TryGetValue(id, out var index) ? index : -1, point.PickScore, point.PhotoLike)).ToArray(), [.. placeTable]);
    }

    public static Snapshot Load(SqliteConnection connection)
    {
      var points = new List<Point>();
      var placeIds = new Dictionary<string, int>(StringComparer.Ordinal);
      var hasPickScores = PipelineSqlite.TableExists(connection, "pick_scores");
      var hasReadings = PipelineSqlite.TableExists(connection, "image_readings");
      using var command = connection.CreateCommand();
      command.CommandText = $"""
          SELECT mi.ordinal, place.latitude, place.longitude, place.own_position, place.place_id,
                 {(hasPickScores ? "ps.pick_score" : "NULL")},
                 {(hasReadings ? "ir.content_type" : "NULL")}
          FROM item_places AS place
          INNER JOIN minnex_items AS mi ON mi.id = place.minnex_item_id AND mi.state = 'active'
          {(hasPickScores ? "LEFT JOIN pick_scores AS ps ON ps.minnex_item_id = mi.id" : string.Empty)}
          {(hasReadings ? "LEFT JOIN image_readings AS ir ON ir.minnex_item_id = mi.id" : string.Empty)}
          WHERE place.context_only = 0;
          """;
      using (var reader = command.ExecuteReader())
      {
        while (reader.Read())
        {
          var place = -1;
          if (!reader.IsDBNull(4))
          {
            var id = reader.GetString(4);
            if (!placeIds.TryGetValue(id, out place))
            {
              place = placeIds.Count;
              placeIds[id] = place;
            }
          }

          var score = reader.IsDBNull(5) ? (float)Minnex.Photos.Sidecar.PickScores.WithoutReadings : (float)reader.GetDouble(5);
          var isPhotoLike = reader.IsDBNull(6) || string.Equals(reader.GetString(6), ImageVocabulary.PhotoContentType, StringComparison.Ordinal);
          points.Add(new Point(reader.GetInt32(0), reader.GetDouble(1), reader.GetDouble(2), reader.GetInt64(3) == 1 ? OwnFlag : InferredFlag, place, score, isPhotoLike));
        }
      }

      var table = LoadPlaces(connection, placeIds, points);
      return Sorted(points.ToArray(), table);
    }

    /// <summary>A new snapshot with the rows of the changed minnex items read again.</summary>
    public Snapshot Patch(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds)
    {
      var changedOrdinals = new HashSet<int>();
      var fresh = new List<Point>();
      var placeIds = placeTable.Select((place, index) => (place.Id, index)).ToDictionary(entry => entry.Id, entry => entry.index, StringComparer.Ordinal);
      var hasPickScores = PipelineSqlite.TableExists(connection, "pick_scores");
      var hasReadings = PipelineSqlite.TableExists(connection, "image_readings");
      using var command = connection.CreateCommand();
      command.CommandText = $"""
          SELECT mi.ordinal, place.latitude, place.longitude, place.own_position, place.place_id, place.context_only, mi.state,
                 {(hasPickScores ? "ps.pick_score" : "NULL")},
                 {(hasReadings ? "ir.content_type" : "NULL")}
          FROM json_each($ids) AS wanted
          INNER JOIN minnex_items AS mi ON mi.id = wanted.value
          LEFT JOIN item_places AS place ON place.minnex_item_id = mi.id
          {(hasPickScores ? "LEFT JOIN pick_scores AS ps ON ps.minnex_item_id = mi.id" : string.Empty)}
          {(hasReadings ? "LEFT JOIN image_readings AS ir ON ir.minnex_item_id = mi.id" : string.Empty)};
          """;
      var ids = command.Parameters.Add("$ids", SqliteType.Text);
      foreach (var chunk in minnexItemIds.Chunk(2_000))
      {
        ids.Value = JsonSerializer.Serialize(chunk);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          var ordinal = reader.GetInt32(0);
          changedOrdinals.Add(ordinal);
          if (reader.IsDBNull(1) || reader.GetInt64(5) == 1 || reader.GetString(6) != "active")
          {
            continue;
          }

          var place = -1;
          if (!reader.IsDBNull(4))
          {
            var id = reader.GetString(4);
            if (!placeIds.TryGetValue(id, out place))
            {
              place = placeIds.Count;
              placeIds[id] = place;
            }
          }

          var score = reader.IsDBNull(7) ? (float)Minnex.Photos.Sidecar.PickScores.WithoutReadings : (float)reader.GetDouble(7);
          var isPhotoLike = reader.IsDBNull(8) || string.Equals(reader.GetString(8), ImageVocabulary.PhotoContentType, StringComparison.Ordinal);
          fresh.Add(new Point(ordinal, reader.GetDouble(1), reader.GetDouble(2), reader.GetInt64(3) == 1 ? OwnFlag : InferredFlag, place, score, isPhotoLike));
        }
      }

      // The kept points are in curve order already: the few fresh ones are sorted and merged in,
      // so a patch costs one pass over the index, not a sort of it.
      fresh.Sort((a, b) => a.Key.CompareTo(b.Key));
      var points = new List<Point>(keys.Length + fresh.Count);
      var freshIndex = 0;
      for (var index = 0; index < keys.Length; index++)
      {
        if (changedOrdinals.Contains(ordinals[index]))
        {
          continue;
        }

        while (freshIndex < fresh.Count && fresh[freshIndex].Key < keys[index])
        {
          points.Add(fresh[freshIndex++]);
        }

        points.Add(new Point(ordinals[index], xs[index], ys[index], keys[index], flags[index], places[index], pickScores[index], photoLike[index]));
      }

      points.AddRange(fresh.Skip(freshIndex));
      return InCurveOrder([.. points], LoadPlaces(connection, placeIds, points));
    }

    private static Snapshot Sorted(Point[] points, MapPlace[] placeTable)
    {
      var sortKeys = new ulong[points.Length];
      for (var index = 0; index < points.Length; index++)
      {
        sortKeys[index] = points[index].Key;
      }

      Array.Sort(sortKeys, points);
      return InCurveOrder(points, placeTable);
    }

    /// <summary>A snapshot of points that are in curve order.</summary>
    private static Snapshot InCurveOrder(Point[] points, MapPlace[] placeTable)
    {
      return new Snapshot(
          points.Select(point => point.Key).ToArray(),
          points.Select(point => point.Ordinal).ToArray(),
          points.Select(point => point.X).ToArray(),
          points.Select(point => point.Y).ToArray(),
          points.Select(point => point.Flag).ToArray(),
          points.Select(point => point.Place).ToArray(),
          points.Select(point => point.PickScore).ToArray(),
          points.Select(point => point.PhotoLike).ToArray(),
          placeTable);
    }

    /// <summary>
    /// The places the points name, with their short names, their towns and countries. A town counts
    /// for area names only when two or more of its places have photos of their own, as in the
    /// Places filter.
    /// </summary>
    private static MapPlace[] LoadPlaces(SqliteConnection connection, Dictionary<string, int> placeIds, IReadOnlyList<Point> points)
    {
      var table = new MapPlace[placeIds.Count];
      var tree = PlaceTree.Load(connection, placeIds.Keys.ToArray());
      var townPlaces = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
      var ownPlaces = new HashSet<int>();
      foreach (var point in points)
      {
        if (point.Flag == OwnFlag && point.Place >= 0)
        {
          ownPlaces.Add(point.Place);
        }
      }

      foreach (var (id, index) in placeIds)
      {
        var row = tree.Find(id);
        var town = row is null ? null : tree.TownOf(row);
        table[index] = new MapPlace(id, ShortName(row?.Name ?? id), town?.Label, row?.Country ?? PlaceNamer.UnnamedCountry, town?.Id, row is null ? null : tree.CountyOf(row)?.Label);
        if (town is not null && ownPlaces.Contains(index))
        {
          if (!townPlaces.TryGetValue(town.Id, out var set))
          {
            set = [];
            townPlaces[town.Id] = set;
          }

          set.Add(index);
        }
      }

      for (var index = 0; index < table.Length; index++)
      {
        if (table[index].TownId is { } town && (!townPlaces.TryGetValue(town, out var set) || set.Count < 2))
        {
          table[index] = table[index] with { Town = null };
        }
      }

      return table;
    }

    /// <summary>The part before the first comma; "Photo area near" becomes "Near".</summary>
    private static string ShortName(string name)
    {
      var text = name.StartsWith("Photo area near ", StringComparison.Ordinal) ? "Near " + name["Photo area near ".Length..] : name;
      var comma = text.IndexOf(',', StringComparison.Ordinal);
      return (comma < 0 || text.StartsWith("Near ", StringComparison.Ordinal) ? text : text[..comma]).Trim();
    }
  }

  private readonly record struct Point(int Ordinal, uint X, uint Y, ulong Key, byte Flag, int Place, float PickScore, bool PhotoLike)
  {
    public Point(int ordinal, double latitude, double longitude, byte flag, int place, float pickScore, bool photoLike)
        : this(ordinal, WebMercator.X(longitude), WebMercator.Y(latitude), 0, flag, place, pickScore, photoLike)
    {
      Key = WebMercator.Interleave(X, Y);
    }
  }
}
