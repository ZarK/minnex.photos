using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The result of a library view query as the map reads it: the minnex item ordinals in display order.
/// The library query layer provides it, so maps show exactly the items of the view, never veiled ones.
/// </summary>
internal interface ILibraryResultSource
{
  /// <summary>The ordinals of the view query's result in display order (the <c>library.query</c> JSON).</summary>
  Task<IReadOnlyList<int>> ResultOrdinalsAsync(JsonElement query, CancellationToken cancellationToken);

  /// <summary>The filter rows the results are read from, for what the map counts by row (the areas rough sorts gave); null when there are none.</summary>
  FacetIndex? Facets { get; }
}

/// <summary>The view query's result, from the library queries.</summary>
internal sealed class LibraryViewResults(LibraryQueries queries) : ILibraryResultSource
{
  public Task<IReadOnlyList<int>> ResultOrdinalsAsync(JsonElement query, CancellationToken cancellationToken) => queries.ResultOrdinalsAsync(query, cancellationToken);

  public FacetIndex? Facets => queries.ViewIndex;
}

/// <summary>
/// A place as a map names areas: its short name, its town when the town has a row of its own in the Places filter, its
/// country, and its county or region.
/// </summary>
internal sealed record MapPlace(string Id, string ShortName, string? Town, string Country, string? TownId, string? County = null);

/// <summary>A cluster of a map view.</summary>
internal sealed record MapCluster(
    int Count,
    double Latitude,
    double Longitude,
    double South,
    double West,
    double North,
    double East,
    string Name,
    string? PlaceId,
    string? Country,
    IReadOnlyList<int> Representatives);

/// <summary>The clusters of one map view: the items' own positions, and the inferred places as a separate set.</summary>
internal sealed record MapClusters(int ZoomStep2, IReadOnlyList<MapCluster> Own, IReadOnlyList<MapCluster> Inferred, int Located, int InferredLocated);

/// <summary>Web Mercator in 32-bit fixed point: the world is 2^32 units wide and tall, north at the top.</summary>
internal static class WebMercator
{
  public const double MaxLatitude = 85.05112878;
  private const double Scale = 4_294_967_296.0;

  public static uint X(double longitude) => ToFixed((longitude + 180) / 360);

  public static uint Y(double latitude)
  {
    var clamped = Math.Clamp(latitude, -MaxLatitude, MaxLatitude) * Math.PI / 180;
    return ToFixed((1 - (Math.Log(Math.Tan(clamped) + (1 / Math.Cos(clamped))) / Math.PI)) / 2);
  }

  public static double Longitude(double x) => (x / Scale * 360) - 180;

  public static double Latitude(double y)
  {
    var n = Math.PI * (1 - (2 * y / Scale));
    return Math.Atan(Math.Sinh(n)) * 180 / Math.PI;
  }

  /// <summary>The Z-order key: the bits of x and y interleaved, x in the even bits.</summary>
  public static ulong Interleave(uint x, uint y) => Spread(x) | (Spread(y) << 1);

  public static uint ToFixed(double unit) => (uint)Math.Clamp(Math.Floor(unit * Scale), 0, Scale - 1);

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  private static ulong Spread(uint value)
  {
    ulong v = value;
    v = (v | (v << 16)) & 0x0000FFFF0000FFFFUL;
    v = (v | (v << 8)) & 0x00FF00FF00FF00FFUL;
    v = (v | (v << 4)) & 0x0F0F0F0F0F0F0F0FUL;
    v = (v | (v << 2)) & 0x3333333333333333UL;
    v = (v | (v << 1)) & 0x5555555555555555UL;
    return v;
  }
}

/// <summary>
/// Clusters the located items of a view result at one zoom step (half steps of the web map zoom),
/// so clusters hold still while the map pans: grid cells as wide as the cluster radius (rounded up
/// to the Z-order grid) are seeded densest first, each seed takes the points within the radius in
/// its own and the 8 cells around it, and clusters whose centres lie closer than 0.85 of the radius
/// become one. It works over the view and a margin of cells around it, aligned to a coarse grid, so
/// a small pan clusters the same points in the same way. Each cluster is named after its places
/// (one place, one town, one country, or the countries; no name when most are unnamed areas) and
/// carries representatives spread evenly through the view's display order.
/// </summary>
internal static class MapClusterer
{
  public const double MergeShare = 0.85;
  public const int DefaultRadiusPx = 38;
  public const int MaxRepresentatives = 12;
  private const int MarginCells = 3;
  private const int AlignCells = 8;

  public static MapClusters Cluster(
      MapPointIndex.Snapshot index,
      IReadOnlyList<int> resultOrdinals,
      double south,
      double west,
      double north,
      double east,
      double zoom,
      double radiusPx,
      int representatives,
      CancellationToken cancellationToken = default)
  {
    var step2 = (int)Math.Round(Math.Clamp(zoom, 0, 22) * 2);
    var worldPixels = 256 * Math.Pow(2, step2 / 2.0);
    var radius = Math.Clamp(radiusPx, 1, 512) / worldPixels * 4_294_967_296.0;
    var level = Math.Clamp((int)Math.Floor(Math.Log2(4_294_967_296.0 / radius)), 0, 32);
    var shift = 64 - (2 * level);
    var cellSize = level == 0 ? 4_294_967_296.0 : Math.Pow(2, 32 - level);

    // The view in the fixed-point world, widened by the margin and aligned outward.
    var x0 = (double)WebMercator.X(west);
    var x1 = (double)WebMercator.X(east);
    var y0 = (double)WebMercator.Y(north);
    var y1 = (double)WebMercator.Y(south);
    var wraps = west > east;
    var align = cellSize * AlignCells;
    var regionX0 = Math.Floor((x0 - (MarginCells * cellSize)) / align) * align;
    var regionX1 = (Math.Floor((x1 + (MarginCells * cellSize)) / align) + 1) * align;
    var regionY0 = Math.Floor((y0 - (MarginCells * cellSize)) / align) * align;
    var regionY1 = (Math.Floor((y1 + (MarginCells * cellSize)) / align) + 1) * align;

    // The view's members, and each one's place in the display order for representatives.
    var maxOrdinal = 0;
    foreach (var ordinal in resultOrdinals)
    {
      maxOrdinal = Math.Max(maxOrdinal, ordinal);
    }

    var rank = ArrayPool<int>.Shared.Rent(maxOrdinal + 1);
    try
    {
      Array.Fill(rank, -1, 0, maxOrdinal + 1);
      for (var position = 0; position < resultOrdinals.Count; position++)
      {
        rank[resultOrdinals[position]] = position;
      }

      var own = ClusterSet(index, MapPointIndex.Snapshot.OwnFlag, rank, maxOrdinal, shift, cellSize, radius, wraps, regionX0, regionX1, regionY0, regionY1, x0, x1, y0, y1, representatives, cancellationToken, out var ownCount);
      var inferred = ClusterSet(index, MapPointIndex.Snapshot.InferredFlag, rank, maxOrdinal, shift, cellSize, radius, wraps, regionX0, regionX1, regionY0, regionY1, x0, x1, y0, y1, representatives, cancellationToken, out var inferredCount);
      return new MapClusters(step2, own, inferred, ownCount, inferredCount);
    }
    finally
    {
      ArrayPool<int>.Shared.Return(rank);
    }
  }

  private static List<MapCluster> ClusterSet(
      MapPointIndex.Snapshot index,
      byte flag,
      int[] rank,
      int maxOrdinal,
      int shift,
      double cellSize,
      double radius,
      bool wraps,
      double regionX0,
      double regionX1,
      double regionY0,
      double regionY1,
      double viewX0,
      double viewX1,
      double viewY0,
      double viewY1,
      int representatives,
      CancellationToken cancellationToken,
      out int located)
  {
    var keys = index.Keys;
    var ordinals = index.Ordinals;
    var xs = index.Xs;
    var ys = index.Ys;
    var flags = index.Flags;

    // One pass along the curve: the points of the set in the region, grouped into cells.
    var members = new List<int>();
    var cellStarts = new List<int>();
    var cellKeys = new List<ulong>();
    located = 0;
    for (var point = 0; point < keys.Length; point++)
    {
      var ordinal = ordinals[point];
      if (flags[point] != flag || ordinal > maxOrdinal || rank[ordinal] < 0)
      {
        continue;
      }

      located++;
      double x = xs[point];
      double y = ys[point];
      var inX = wraps ? x >= regionX0 || x < regionX1 : x >= regionX0 && x < regionX1;
      if (!inX || y < regionY0 || y >= regionY1)
      {
        continue;
      }

      var cell = shift >= 64 ? 0UL : keys[point] >> shift;
      if (cellKeys.Count == 0 || cellKeys[^1] != cell)
      {
        cellKeys.Add(cell);
        cellStarts.Add(members.Count);
      }

      members.Add(point);
    }

    cellStarts.Add(members.Count);
    cancellationToken.ThrowIfCancellationRequested();
    var cellCount = cellKeys.Count;
    var cellIndex = new Dictionary<ulong, int>(cellCount);
    for (var cell = 0; cell < cellCount; cell++)
    {
      cellIndex[cellKeys[cell]] = cell;
    }

    // Densest cells first; the curve order breaks ties, so the same points always seed the same way.
    var order = new int[cellCount];
    var sizes = new int[cellCount];
    for (var cell = 0; cell < cellCount; cell++)
    {
      order[cell] = cell;
      sizes[cell] = cellStarts[cell + 1] - cellStarts[cell];
    }

    Array.Sort(order, (a, b) => sizes[a] != sizes[b] ? sizes[b].CompareTo(sizes[a]) : a.CompareTo(b));
    var owner = new int[members.Count];
    Array.Fill(owner, -1);
    var remaining = (int[])sizes.Clone();
    var clusters = new List<Building>();
    var radiusSquared = radius * radius;
    foreach (var seedCell in order)
    {
      while (remaining[seedCell] > 0)
      {
        // The seed is the free point of the cell nearest to the centre of its free points.
        double sumX = 0;
        double sumY = 0;
        var free = 0;
        for (var member = cellStarts[seedCell]; member < cellStarts[seedCell + 1]; member++)
        {
          if (owner[member] < 0)
          {
            sumX += xs[members[member]];
            sumY += ys[members[member]];
            free++;
          }
        }

        var centreX = sumX / free;
        var centreY = sumY / free;
        var seed = -1;
        var best = double.MaxValue;
        for (var member = cellStarts[seedCell]; member < cellStarts[seedCell + 1]; member++)
        {
          if (owner[member] >= 0)
          {
            continue;
          }

          var dx = xs[members[member]] - centreX;
          var dy = ys[members[member]] - centreY;
          var d = (dx * dx) + (dy * dy);
          if (d < best)
          {
            best = d;
            seed = member;
          }
        }

        var cluster = new Building(clusters.Count);
        double seedX = xs[members[seed]];
        double seedY = ys[members[seed]];
        var (cellX, cellY) = Deinterleave(cellKeys[seedCell]);
        for (var dy = -1; dy <= 1; dy++)
        {
          for (var dx = -1; dx <= 1; dx++)
          {
            if (!cellIndex.TryGetValue(Interleave((uint)(cellX + dx), (uint)(cellY + dy)), out var neighbour) || remaining[neighbour] == 0)
            {
              continue;
            }

            for (var member = cellStarts[neighbour]; member < cellStarts[neighbour + 1]; member++)
            {
              if (owner[member] >= 0)
              {
                continue;
              }

              var px = (double)xs[members[member]];
              var py = (double)ys[members[member]];
              if (((px - seedX) * (px - seedX)) + ((py - seedY) * (py - seedY)) <= radiusSquared || member == seed)
              {
                owner[member] = cluster.Id;
                remaining[neighbour]--;
                cluster.Add(px, py);
              }
            }
          }
        }

        clusters.Add(cluster);
      }
    }

    cancellationToken.ThrowIfCancellationRequested();
    MergeClose(clusters, radius * MergeShare, cellSize);

    // The clusters whose centre is in the view, with their members for names and representatives.
    var alive = clusters.Where(cluster => cluster.MergedInto < 0 && InView(cluster.X, cluster.Y, wraps, viewX0, viewX1, viewY0, viewY1)).ToArray();
    var shown = new Dictionary<int, Building>(alive.Length);
    foreach (var cluster in alive)
    {
      shown[cluster.Id] = cluster;
      cluster.Members = [];
    }

    for (var member = 0; member < members.Count; member++)
    {
      var root = Root(clusters, owner[member]);
      if (shown.TryGetValue(root, out var cluster))
      {
        cluster.Members!.Add(members[member]);
      }
    }

    var result = new List<MapCluster>(alive.Length);
    var counts = new int[Math.Max(1, index.PlaceTable.Count)];
    var ordered = alive.OrderByDescending(cluster => cluster.Count).ThenBy(cluster => cluster.Id).ToArray();
    var names = ordered.Select(cluster => AreaNames(index, cluster.Members!, counts)).ToArray();
    // A circle named after its country is one of several in that country only by chance of the zoom: when another
    // circle in view lies in the same country, it takes the name of its county or region instead.
    var circlesPerCountry = names.Where(area => area.Country is not null).GroupBy(area => area.Country!, StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
    for (var at = 0; at < ordered.Length; at++)
    {
      var cluster = ordered[at];
      var area = names[at];
      var name = area.ByCountry && area.ByCounty is { } county && circlesPerCountry.GetValueOrDefault(area.Country!) > 1 ? county : area.Name;
      var (placeId, country) = (area.PlaceId, area.Country);
      var picks = Representatives(index, cluster.Members!, rank, Math.Clamp(representatives, 0, MaxRepresentatives));
      result.Add(new MapCluster(
          cluster.Count,
          WebMercator.Latitude(cluster.Y),
          WebMercator.Longitude(cluster.X),
          WebMercator.Latitude(cluster.MaxY),
          WebMercator.Longitude(cluster.MinX),
          WebMercator.Latitude(cluster.MinY),
          WebMercator.Longitude(cluster.MaxX),
          name,
          placeId,
          country,
          picks));
    }

    return result;
  }

  /// <summary>
  /// Clusters whose centres are closer than the merge distance become one, in rounds until none are.
  /// Each round reads the centres as they were at its start: the clusters, biggest first, each take
  /// every cluster within the distance that no merge of the round has touched yet.
  /// </summary>
  private static void MergeClose(List<Building> clusters, double distance, double cellSize)
  {
    var distanceSquared = distance * distance;
    for (var round = 0; round < 64; round++)
    {
      var alive = clusters.Where(cluster => cluster.MergedInto < 0).ToArray();
      var centres = alive.ToDictionary(cluster => cluster.Id, cluster => (cluster.X, cluster.Y));
      var grid = new Dictionary<(long, long), List<Building>>();
      foreach (var cluster in alive)
      {
        var key = ((long)Math.Floor(cluster.X / cellSize), (long)Math.Floor(cluster.Y / cellSize));
        if (!grid.TryGetValue(key, out var list))
        {
          list = [];
          grid[key] = list;
        }

        list.Add(cluster);
      }

      var touched = new HashSet<int>();
      foreach (var cluster in alive.OrderByDescending(cluster => cluster.Count).ThenBy(cluster => cluster.Id))
      {
        if (touched.Contains(cluster.Id))
        {
          continue;
        }

        var (x, y) = centres[cluster.Id];
        var gx = (long)Math.Floor(x / cellSize);
        var gy = (long)Math.Floor(y / cellSize);
        var near = new List<Building>();
        for (var dy = -1; dy <= 1; dy++)
        {
          for (var dx = -1; dx <= 1; dx++)
          {
            if (!grid.TryGetValue((gx + dx, gy + dy), out var list))
            {
              continue;
            }

            foreach (var other in list)
            {
              var (ox, oy) = centres[other.Id];
              if (other.Id != cluster.Id && !touched.Contains(other.Id) && (((ox - x) * (ox - x)) + ((oy - y) * (oy - y))) <= distanceSquared)
              {
                near.Add(other);
              }
            }
          }
        }

        if (near.Count == 0)
        {
          continue;
        }

        touched.Add(cluster.Id);
        foreach (var other in near.OrderBy(other => other.Id))
        {
          cluster.Absorb(other);
          touched.Add(other.Id);
        }
      }

      if (touched.Count == 0)
      {
        return;
      }
    }
  }

  private static int Root(List<Building> clusters, int id)
  {
    while (id >= 0 && clusters[id].MergedInto >= 0)
    {
      id = clusters[id].MergedInto;
    }

    return id;
  }

  private static bool InView(double x, double y, bool wraps, double x0, double x1, double y0, double y1) =>
      (wraps ? x >= x0 || x <= x1 : x >= x0 && x <= x1) && y >= y0 && y <= y1;

  /// <summary>
  /// The area name of a group of points: a place with 80% of them (its short name), else a town with
  /// 80% (only towns with a row of their own), else nothing when named countries hold less than 60%,
  /// else a country with 80% of the named, else "A and B" or "A and N more".
  /// </summary>
  internal static (string Name, string? PlaceId, string? Country) AreaName(MapPointIndex.Snapshot index, IReadOnlyList<int> points, int[] counts)
  {
    var area = AreaNames(index, points, counts);
    return (area.Name, area.PlaceId, area.Country);
  }

  /// <summary>
  /// The area name of a group of points, whether it is its country's name, and the name of its county or region (one
  /// with 80% of the points that name one, else "A and B" or "A and N more"), for when the country's name would not
  /// tell it apart from the other circles in that country.
  /// </summary>
  internal static (string Name, string? PlaceId, string? Country, bool ByCountry, string? ByCounty) AreaNames(MapPointIndex.Snapshot index, IReadOnlyList<int> points, int[] counts)
  {
    var places = index.Places;
    var table = index.PlaceTable;
    var touched = new List<int>();
    foreach (var point in points)
    {
      var place = places[point];
      if (place >= 0 && counts[place]++ == 0)
      {
        touched.Add(place);
      }
    }

    // The scratch counts are left at zero for the next cluster.
    var placeCounts = new Dictionary<int, int>(touched.Count);
    foreach (var place in touched)
    {
      placeCounts[place] = counts[place];
      counts[place] = 0;
    }

    var (name, placeId, country) = AreaName(table, placeCounts, points.Count);
    var byCountry = country is not null && name == country;
    return (name, placeId, country, byCountry, byCountry ? CountyName(table, placeCounts) : null);
  }

  /// <summary>The county or region most of the points lie in, or the two most, or null when none is known.</summary>
  private static string? CountyName(IReadOnlyList<MapPlace> table, Dictionary<int, int> placeCounts)
  {
    var counties = placeCounts.Where(entry => table[entry.Key].County is not null)
        .GroupBy(entry => table[entry.Key].County!, StringComparer.Ordinal)
        .Select(group => (County: group.Key, Count: group.Sum(entry => entry.Value)))
        .OrderByDescending(entry => entry.Count).ThenBy(entry => entry.County, StringComparer.Ordinal).ToArray();
    if (counties.Length == 0)
    {
      return null;
    }

    var total = counties.Sum(entry => entry.Count);
    return counties.Length == 1 || counties[0].Count >= total * 0.8 ? counties[0].County
        : counties.Length == 2 ? $"{counties[0].County} and {counties[1].County}"
        : $"{counties[0].County} and {counties.Length - 1} more";
  }

  private static (string Name, string? PlaceId, string? Country) AreaName(IReadOnlyList<MapPlace> table, Dictionary<int, int> placeCounts, int total)
  {
    var townCounts = new Dictionary<(string Town, string Country), int>();
    var countryCounts = new Dictionary<string, int>(StringComparer.Ordinal);
    foreach (var (place, count) in placeCounts)
    {
      var record = table[place];
      countryCounts[record.Country] = countryCounts.GetValueOrDefault(record.Country) + count;
      if (record.Town is { } town)
      {
        townCounts[(town, record.Country)] = townCounts.GetValueOrDefault((town, record.Country)) + count;
      }
    }

    var topPlace = placeCounts.OrderByDescending(entry => entry.Value).ThenBy(entry => table[entry.Key].Id, StringComparer.Ordinal).FirstOrDefault();
    string? topPlaceId = placeCounts.Count > 0 ? table[topPlace.Key].Id : null;
    if (placeCounts.Count > 0 && topPlace.Value >= total * 0.8)
    {
      var place = table[topPlace.Key];
      return (place.ShortName, place.Id, place.Country);
    }

    var topTown = townCounts.OrderByDescending(entry => entry.Value).ThenBy(entry => entry.Key.Town, StringComparer.Ordinal).FirstOrDefault();
    if (townCounts.Count > 0 && topTown.Value >= total * 0.8)
    {
      return (topTown.Key.Town, topPlaceId, topTown.Key.Country);
    }

    var named = countryCounts.Where(entry => entry.Key != PlaceNamer.UnnamedCountry).OrderByDescending(entry => entry.Value).ThenBy(entry => entry.Key, StringComparer.Ordinal).ToArray();
    var namedCount = named.Sum(entry => entry.Value);
    var all = countryCounts.Values.Sum();
    if (named.Length == 0 || namedCount < all * 0.6)
    {
      return (string.Empty, topPlaceId, null);
    }

    if (named.Length == 1 || named[0].Value >= namedCount * 0.8)
    {
      return (named[0].Key, topPlaceId, named[0].Key);
    }

    return (named.Length == 2 ? $"{named[0].Key} and {named[1].Key}" : $"{named[0].Key} and {named.Length - 1} more", topPlaceId, null);
  }

  /// <summary>
  /// Up to <paramref name="count"/> members spread through the view's display order: the span of the
  /// members' positions in that order is cut into equal parts, and each part picks its highest-scoring
  /// photo-like member (using distance to the part's midpoint as tie-breaker). One pass, whatever the size.
  /// </summary>
  private static IReadOnlyList<int> Representatives(MapPointIndex.Snapshot index, List<int> points, int[] rank, int count)
  {
    if (count == 0 || points.Count == 0)
    {
      return [];
    }

    var ordinals = index.Ordinals;
    var scores = index.PickScores;
    var photoLike = index.PhotoLike;
    var low = int.MaxValue;
    var high = int.MinValue;
    foreach (var point in points)
    {
      var position = rank[ordinals[point]];
      low = Math.Min(low, position);
      high = Math.Max(high, position);
    }

    var parts = Math.Min(count, points.Count);
    var span = (double)(high - low + 1) / parts;
    var picks = new int[parts];
    var bestPhoto = new bool[parts];
    var bestScore = new float[parts];
    var distances = new double[parts];
    Array.Fill(picks, -1);
    Array.Fill(bestScore, float.NegativeInfinity);
    Array.Fill(distances, double.MaxValue);
    foreach (var point in points)
    {
      var position = rank[ordinals[point]];
      var part = Math.Min(parts - 1, (int)((position - low) / span));
      var distance = Math.Abs(position - (low + ((part + 0.5) * span)));
      var isPhoto = photoLike[point];
      var score = scores[point];
      var better = picks[part] < 0
          || (isPhoto != bestPhoto[part] ? isPhoto
              : score != bestScore[part] ? score > bestScore[part]
              : distance < distances[part]);
      if (better)
      {
        bestPhoto[part] = isPhoto;
        bestScore[part] = score;
        distances[part] = distance;
        picks[part] = ordinals[point];
      }
    }

    return picks.Where(pick => pick >= 0).ToArray();
  }

  private static (long X, long Y) Deinterleave(ulong key) => (Compact(key), Compact(key >> 1));

  private static ulong Interleave(uint x, uint y) => WebMercator.Interleave(x, y);

  private static long Compact(ulong value)
  {
    value &= 0x5555555555555555UL;
    value = (value | (value >> 1)) & 0x3333333333333333UL;
    value = (value | (value >> 2)) & 0x0F0F0F0F0F0F0F0FUL;
    value = (value | (value >> 4)) & 0x00FF00FF00FF00FFUL;
    value = (value | (value >> 8)) & 0x0000FFFF0000FFFFUL;
    value = (value | (value >> 16)) & 0x00000000FFFFFFFFUL;
    return (long)value;
  }

  private sealed class Building
  {
    private double sumX;
    private double sumY;

    public Building(int id) => Id = id;

    public int Id { get; }

    public int Count { get; private set; }

    public double X => sumX / Count;

    public double Y => sumY / Count;

    public double MinX { get; private set; } = double.MaxValue;

    public double MaxX { get; private set; } = double.MinValue;

    public double MinY { get; private set; } = double.MaxValue;

    public double MaxY { get; private set; } = double.MinValue;

    public int MergedInto { get; private set; } = -1;

    public List<int>? Members { get; set; }

    public void Add(double x, double y)
    {
      sumX += x;
      sumY += y;
      Count++;
      MinX = Math.Min(MinX, x);
      MaxX = Math.Max(MaxX, x);
      MinY = Math.Min(MinY, y);
      MaxY = Math.Max(MaxY, y);
    }

    public void Absorb(Building other)
    {
      sumX += other.sumX;
      sumY += other.sumY;
      Count += other.Count;
      MinX = Math.Min(MinX, other.MinX);
      MaxX = Math.Max(MaxX, other.MaxX);
      MinY = Math.Min(MinY, other.MinY);
      MaxY = Math.Max(MaxY, other.MaxY);
      other.MergedInto = Id;
    }
  }
}
