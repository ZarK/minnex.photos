using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The time zone of a position, offline, from timezone-boundary-builder's zone outlines (the comprehensive set
/// without oceans: every IANA zone with its own area, so a position in Norway is in Europe/Oslo). Land zones reach
/// out over the territorial waters. The world is a grid of 0.25° cells, each half-open (a position on the south or
/// west edge of a cell is in it). A cell that no outline crosses holds its one zone, or none at sea. A cell that
/// outlines cross holds each zone's outline clipped to the cell, kept in the index file and read the first time a
/// position falls in the cell. A position in no zone is at sea: it takes the nautical zone of its 15° band of
/// longitude (<c>Etc/GMT±N</c>), the same bands as the builder's ocean zones.
/// </summary>
public sealed class TimeZoneAreas : IDisposable
{
  public const string SourceName = "Time zone boundaries: timezone-boundary-builder (ODbL); © OpenStreetMap contributors";

  public const double CellDegrees = 0.25;
  public const int Columns = 1440;
  public const int Rows = 720;

  private const string IndexKind = "time-zones";
  private const int IndexVersion = 1;
  private const double Units = 1e7;

  // A cell of the grid: 0 at sea, zone index + 1 for a cell in one zone, -(mixed cell number + 1) for a cell outlines cross.
  private readonly string[] zones;
  private readonly string[][] single;
  private readonly int[] cells;
  private readonly long[] blockStarts;
  private readonly byte[]? blocks;
  private readonly SafeFileHandle? file;
  private readonly long blocksBase;
  private readonly ConcurrentDictionary<int, MixedCell> cache = new();

  private TimeZoneAreas(string[] zones, int[] cells, long[] blockStarts, byte[]? blocks, SafeFileHandle? file, long blocksBase)
  {
    this.zones = zones;
    single = zones.Select(zone => new[] { zone }).ToArray();
    this.cells = cells;
    this.blockStarts = blockStarts;
    this.blocks = blocks;
    this.file = file;
    this.blocksBase = blocksBase;
  }

  /// <summary>The zones the outlines name, in the order of the source.</summary>
  public IReadOnlyList<string> Zones => zones;

  /// <summary>The number of cells that outlines cross.</summary>
  public int MixedCells => blockStarts.Length - 1;

  /// <summary>The bytes of the clipped outlines of the mixed cells.</summary>
  public long OutlineBytes => blockStarts[^1];

  /// <summary>The mixed cells read so far.</summary>
  public int CellsRead => cache.Count;

  /// <summary>The zone outlines in <paramref name="root"/>: timezones.geojson.zip, else another timezones*.geojson.zip.</summary>
  public static string? FindSource(string root)
  {
    if (!Directory.Exists(root))
    {
      return null;
    }

    var comprehensive = Path.Combine(root, "timezones.geojson.zip");
    return File.Exists(comprehensive)
            ? comprehensive
            : Directory.EnumerateFiles(root, "timezones*.geojson.zip").Order(StringComparer.Ordinal).FirstOrDefault();
  }

  /// <summary>
  /// Loads the zones of <paramref name="path"/> (a zip holding the GeoJSON, or the GeoJSON itself) from
  /// <paramref name="indexPath"/>, building the index from the source first when it is missing or stale.
  /// </summary>
  public static TimeZoneAreas Load(string path, string indexPath)
  {
    var signature = GeodataIndexFile.SourceSignature([path]);
    if (Open(indexPath, signature) is { } opened)
    {
      return opened;
    }

    var built = Build(path);
    GeodataIndexFile.Write(indexPath, IndexKind, IndexVersion, signature, writer =>
    {
      writer.WriteStrings(built.Zones);
      writer.WriteArray(built.Cells);
      writer.WriteArray(built.BlockStarts);
      built.WriteBlocks(writer);
    });
    return Open(indexPath, signature) ?? throw new IOException($"The time-zone index {indexPath} could not be read after it was written.");
  }

  /// <summary>Builds the zones of a GeoJSON FeatureCollection in memory (tests and small sources).</summary>
  public static TimeZoneAreas Load(byte[] geojson)
  {
    var builder = new Builder();
    using (var stream = new MemoryStream(geojson, writable: false))
    {
      GeoJson.ForEachFeature(stream, builder.AddFeature);
    }

    var built = builder.Finish();
    using var blocks = new MemoryStream();
    using (var writer = new BinaryWriter(blocks, System.Text.Encoding.UTF8, leaveOpen: true))
    {
      built.WriteBlocks(writer);
    }

    return new TimeZoneAreas(built.Zones, built.Cells, built.BlockStarts, blocks.ToArray(), null, 0);
  }

  /// <summary>
  /// The zones whose area holds the position, in the order of the source; empty at sea. Where outlines overlap
  /// (disputed areas) there is more than one.
  /// </summary>
  public IReadOnlyList<string> LandZonesAt(double lat, double lon)
  {
    if (!double.IsFinite(lat) || !double.IsFinite(lon) || lat is < -90 or > 90 || lon is < -180 or > 180)
    {
      return [];
    }

    var cell = CellOf(lat, lon);
    var value = cells[cell];
    if (value >= 0)
    {
      return value == 0 ? [] : single[value - 1];
    }

    // The sum that picked the cell can round a position a hair off the cell onto its edge: the test then keeps it on the edge.
    var (column, row) = (cell % Columns, cell / Columns);
    var x = Math.Clamp(lon * Units, (-180 + (column * CellDegrees)) * Units, (-180 + ((column + 1) * CellDegrees)) * Units);
    var y = Math.Clamp(lat * Units, (-90 + (row * CellDegrees)) * Units, (-90 + ((row + 1) * CellDegrees)) * Units);
    return Mixed(-value - 1).ZonesAt(x, y, zones);
  }

  /// <summary>The first zone whose area holds the position, else the nautical zone at sea; null for no position.</summary>
  public string? ZoneAt(double lat, double lon)
  {
    if (!double.IsFinite(lat) || !double.IsFinite(lon) || lat is < -90 or > 90 || lon is < -180 or > 180)
    {
      return null;
    }

    return LandZonesAt(lat, lon) is [var first, ..] ? first : SeaZone(lon);
  }

  /// <summary>
  /// The nautical zone of a longitude: <c>Etc/GMT</c> within 7.5° of Greenwich, <c>Etc/GMT+N</c> for the Nth 15° band
  /// west (UTC−N) and <c>Etc/GMT-N</c> for the Nth band east (UTC+N), up to 12.
  /// </summary>
  public static string SeaZone(double lon)
  {
    var hours = -(int)Math.Clamp(Math.Round(lon / 15, MidpointRounding.AwayFromZero), -12, 12);
    return hours switch
    {
      0 => "Etc/GMT",
      > 0 => $"Etc/GMT+{hours}",
      _ => $"Etc/GMT{hours}",
    };
  }

  /// <summary>True for a nautical zone (<c>Etc/…</c>): a position at sea.</summary>
  public static bool IsSeaZone(string? zone) => zone is not null && zone.StartsWith("Etc/", StringComparison.Ordinal);

  public void Dispose() => file?.Dispose();

  private static int CellOf(double lat, double lon)
  {
    var row = Math.Clamp((int)Math.Floor((lat + 90) / CellDegrees), 0, Rows - 1);
    var column = Math.Clamp((int)Math.Floor((lon + 180) / CellDegrees), 0, Columns - 1);
    return (row * Columns) + column;
  }

  private static TimeZoneAreas? Open(string indexPath, string signature)
  {
    long blocksBase;
    string[] zones;
    int[] cells;
    long[] blockStarts;
    using (var reader = GeodataIndexFile.OpenReader(indexPath, IndexKind, IndexVersion, signature))
    {
      if (reader is null)
      {
        return null;
      }

      zones = reader.ReadStrings();
      cells = reader.ReadArray<int>();
      blockStarts = reader.ReadArray<long>();
      blocksBase = reader.BaseStream.Position;
    }

    if (cells.Length != Columns * Rows || blockStarts.Length == 0)
    {
      return null;
    }

    var file = File.OpenHandle(indexPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, FileOptions.RandomAccess);
    if (RandomAccess.GetLength(file) < blocksBase + blockStarts[^1])
    {
      file.Dispose();
      return null;
    }

    return new TimeZoneAreas(zones, cells, blockStarts, null, file, blocksBase);
  }

  private MixedCell Mixed(int number)
  {
    if (cache.TryGetValue(number, out var read))
    {
      return read;
    }

    var length = checked((int)(blockStarts[number + 1] - blockStarts[number]));
    var bytes = new byte[length];
    if (blocks is not null)
    {
      Array.Copy(blocks, blockStarts[number], bytes, 0, length);
    }
    else
    {
      var done = 0;
      while (done < length)
      {
        var count = RandomAccess.Read(file!, bytes.AsSpan(done), blocksBase + blockStarts[number] + done);
        if (count == 0)
        {
          throw new EndOfStreamException("The time-zone index ends inside a cell.");
        }

        done += count;
      }
    }

    // A library touches few cells; one that roams the whole world starts the cache over rather than growing without end.
    if (cache.Count >= 8192)
    {
      cache.Clear();
    }

    return cache.GetOrAdd(number, MixedCell.Parse(bytes));
  }

  private static TimeZoneAreas.BuiltIndex Build(string path)
  {
    var builder = new Builder();
    if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
    {
      using var zip = ZipFile.OpenRead(path);
      var entry = zip.Entries.FirstOrDefault(candidate => candidate.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || candidate.FullName.EndsWith(".geojson", StringComparison.OrdinalIgnoreCase))
              ?? throw new InvalidDataException($"{path} holds no GeoJSON file.");
      using var stream = entry.Open();
      GeoJson.ForEachFeature(stream, builder.AddFeature);
    }
    else
    {
      using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
      GeoJson.ForEachFeature(stream, builder.AddFeature);
    }

    return builder.Finish();
  }

  /// <summary>The clipped outlines of one mixed cell: rings of whole 1e-7 degrees, grouped by zone.</summary>
  private sealed class MixedCell
  {
    private readonly ushort[] ringZones;
    private readonly int[][] rings;
    private readonly int[] bounds;

    private MixedCell(ushort[] ringZones, int[][] rings, int[] bounds)
    {
      this.ringZones = ringZones;
      this.rings = rings;
      this.bounds = bounds;
    }

    public static MixedCell Parse(byte[] bytes)
    {
      var span = bytes.AsSpan();
      var zoneCount = MemoryMarshal.Read<ushort>(span);
      var at = 2;
      var ringZones = new List<ushort>();
      var rings = new List<int[]>();
      for (var z = 0; z < zoneCount; z++)
      {
        var zone = MemoryMarshal.Read<ushort>(span[at..]);
        var ringCount = MemoryMarshal.Read<ushort>(span[(at + 2)..]);
        at += 4;
        for (var r = 0; r < ringCount; r++)
        {
          var points = MemoryMarshal.Read<int>(span[at..]);
          at += 4;
          var ring = MemoryMarshal.Cast<byte, int>(span.Slice(at, points * 8)).ToArray();
          at += points * 8;
          ringZones.Add(zone);
          rings.Add(ring);
        }
      }

      var bounds = new int[rings.Count * 4];
      for (var r = 0; r < rings.Count; r++)
      {
        var ring = rings[r];
        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        for (var i = 0; i < ring.Length; i += 2)
        {
          minX = Math.Min(minX, ring[i]);
          maxX = Math.Max(maxX, ring[i]);
          minY = Math.Min(minY, ring[i + 1]);
          maxY = Math.Max(maxY, ring[i + 1]);
        }

        (bounds[4 * r], bounds[(4 * r) + 1], bounds[(4 * r) + 2], bounds[(4 * r) + 3]) = (minX, minY, maxX, maxY);
      }

      return new MixedCell([.. ringZones], [.. rings], bounds);
    }

    /// <summary>The zones holding the point: per zone, an odd number of its rings hold it (even-odd rule).</summary>
    public IReadOnlyList<string> ZonesAt(double x, double y, string[] names)
    {
      List<string>? found = null;
      var r = 0;
      while (r < rings.Length)
      {
        var zone = ringZones[r];
        var inside = false;
        for (; r < rings.Length && ringZones[r] == zone; r++)
        {
          if (y >= bounds[(4 * r) + 1] && y <= bounds[(4 * r) + 3] && x <= bounds[(4 * r) + 2] && Crosses(rings[r], x, y))
          {
            inside = !inside;
          }
        }

        if (inside)
        {
          (found ??= []).Add(names[zone]);
        }
      }

      return found ?? (IReadOnlyList<string>)[];
    }

    /// <summary>True when a ray from the point towards east crosses the ring an odd number of times.</summary>
    private static bool Crosses(int[] ring, double x, double y)
    {
      var inside = false;
      var points = ring.Length / 2;
      for (int i = 0, j = points - 1; i < points; j = i++)
      {
        double xi = ring[2 * i], yi = ring[(2 * i) + 1], xj = ring[2 * j], yj = ring[(2 * j) + 1];
        if ((yi > y) != (yj > y) && x < ((xj - xi) * (y - yi) / (yj - yi)) + xi)
        {
          inside = !inside;
        }
      }

      return inside;
    }
  }

  /// <summary>The grid, the mixed cells' block offsets and their clipped outlines, ready to write.</summary>
  private sealed record BuiltIndex(string[] Zones, int[] Cells, long[] BlockStarts, IReadOnlyList<IReadOnlyList<(ushort Zone, List<int[]> Rings)>> Blocks)
  {
    public void WriteBlocks(BinaryWriter writer)
    {
      foreach (var block in Blocks)
      {
        writer.Write((ushort)block.Count);
        foreach (var (zone, rings) in block)
        {
          writer.Write(zone);
          writer.Write(checked((ushort)rings.Count));
          foreach (var ring in rings)
          {
            writer.Write(ring.Length / 2);
            writer.Write(MemoryMarshal.AsBytes(ring.AsSpan()));
          }
        }
      }
    }
  }

  /// <summary>
  /// Builds the grid from the zones' polygons, one polygon at a time. A polygon's cell range is halved again and
  /// again (Sutherland–Hodgman clipping of each ring to each half) until a part has no edge inside it, which the
  /// polygon then covers wholly or not at all, or until the part is one cell, which keeps the clipped rings.
  /// </summary>
  private sealed class Builder
  {
    private readonly List<string> zones = [];
    private readonly Dictionary<string, ushort> zoneIndex = new(StringComparer.Ordinal);
    private readonly ushort[] firstFull = new ushort[Columns * Rows];
    private readonly Dictionary<int, List<ushort>> moreFull = [];
    private readonly Dictionary<int, List<(ushort Zone, int[] Ring)>> partial = [];

    public void AddFeature(JsonElement feature)
    {
      if (!feature.TryGetProperty("geometry", out var geometry) || geometry.ValueKind != JsonValueKind.Object
          || !feature.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object
          || GeoJson.Text(properties, "tzid") is not { } name)
      {
        return;
      }

      if (!zoneIndex.TryGetValue(name, out var zone))
      {
        zone = checked((ushort)zones.Count);
        zoneIndex[name] = zone;
        zones.Add(name);
      }

      foreach (var polygon in GeoJson.Polygons(geometry))
      {
        AddPolygon(zone, polygon.Where(ring => ring.Length >= 6).ToList());
      }
    }

    public BuiltIndex Finish()
    {
      var cells = new int[Columns * Rows];
      var starts = new List<long> { 0 };
      var blocks = new List<IReadOnlyList<(ushort, List<int[]>)>>();
      long size = 0;
      for (var cell = 0; cell < cells.Length; cell++)
      {
        partial.TryGetValue(cell, out var parts);
        moreFull.TryGetValue(cell, out var others);
        if (parts is null && others is null)
        {
          cells[cell] = firstFull[cell];
          continue;
        }

        var byZone = new SortedDictionary<ushort, List<int[]>>();
        void Add(ushort zone, int[] ring)
        {
          if (!byZone.TryGetValue(zone, out var list))
          {
            byZone[zone] = list = [];
          }

          list.Add(ring);
        }

        var rectangle = Rectangle(cell);
        if (firstFull[cell] > 0)
        {
          Add((ushort)(firstFull[cell] - 1), rectangle);
        }

        foreach (var zone in others ?? [])
        {
          Add(zone, rectangle);
        }

        foreach (var (zone, ring) in parts ?? [])
        {
          Add(zone, ring);
        }

        var block = byZone.Select(pair => (pair.Key, pair.Value)).ToList();
        size += 2 + block.Sum(entry => 4 + entry.Value.Sum(ring => 4 + ((long)ring.Length * 4)));
        cells[cell] = -(blocks.Count + 1);
        blocks.Add(block);
        starts.Add(size);
      }

      return new BuiltIndex([.. zones], cells, [.. starts], blocks);
    }

    private static int[] Rectangle(int cell)
    {
      var (x0, y0) = (Units * Lon(cell % Columns), Units * Lat(cell / Columns));
      var (x1, y1) = (Units * Lon((cell % Columns) + 1), Units * Lat((cell / Columns) + 1));
      return [(int)Math.Round(x0), (int)Math.Round(y0), (int)Math.Round(x1), (int)Math.Round(y0), (int)Math.Round(x1), (int)Math.Round(y1), (int)Math.Round(x0), (int)Math.Round(y1)];
    }

    private static double Lon(int column) => -180 + (column * CellDegrees);

    private static double Lat(int row) => -90 + (row * CellDegrees);

    private static int Column(double lon) => Math.Clamp((int)Math.Floor((lon + 180) / CellDegrees), 0, Columns - 1);

    private static int Row(double lat) => Math.Clamp((int)Math.Floor((lat + 90) / CellDegrees), 0, Rows - 1);

    private void AddPolygon(ushort zone, List<double[]> rings)
    {
      if (rings.Count == 0)
      {
        return;
      }

      double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
      foreach (var ring in rings)
      {
        for (var i = 0; i < ring.Length; i += 2)
        {
          minX = Math.Min(minX, ring[i]);
          maxX = Math.Max(maxX, ring[i]);
          minY = Math.Min(minY, ring[i + 1]);
          maxY = Math.Max(maxY, ring[i + 1]);
        }
      }

      Split(zone, Column(minX), Row(minY), Column(maxX), Row(maxY), rings);
    }

    private void Split(ushort zone, int c0, int r0, int c1, int r1, List<double[]> rings)
    {
      if (rings.Count == 0)
      {
        return;
      }

      double x0 = Lon(c0), x1 = Lon(c1 + 1), y0 = Lat(r0), y1 = Lat(r1 + 1);
      if (!rings.Any(ring => HasInnerEdge(ring, x0, y0, x1, y1)))
      {
        // No edge inside: the polygon covers the whole part or none of it.
        if (Contains(rings, (x0 + x1) / 2, (y0 + y1) / 2))
        {
          for (var r = r0; r <= r1; r++)
          {
            for (var c = c0; c <= c1; c++)
            {
              MarkFull((r * Columns) + c, zone);
            }
          }
        }

        return;
      }

      if (c0 == c1 && r0 == r1)
      {
        var cell = (r0 * Columns) + c0;
        if (!partial.TryGetValue(cell, out var list))
        {
          partial[cell] = list = [];
        }

        foreach (var ring in rings)
        {
          var units = new int[ring.Length];
          for (var i = 0; i < ring.Length; i++)
          {
            units[i] = (int)Math.Round(ring[i] * Units);
          }

          list.Add((zone, units));
        }

        return;
      }

      if (c1 - c0 >= r1 - r0)
      {
        var middle = (c0 + c1 + 1) / 2;
        var line = Lon(middle);
        Split(zone, c0, r0, middle - 1, r1, Clip(rings, line, vertical: true, keepBelow: true));
        Split(zone, middle, r0, c1, r1, Clip(rings, line, vertical: true, keepBelow: false));
      }
      else
      {
        var middle = (r0 + r1 + 1) / 2;
        var line = Lat(middle);
        Split(zone, c0, r0, c1, middle - 1, Clip(rings, line, vertical: false, keepBelow: true));
        Split(zone, c0, middle, c1, r1, Clip(rings, line, vertical: false, keepBelow: false));
      }
    }

    private void MarkFull(int cell, ushort zone)
    {
      if (firstFull[cell] == 0)
      {
        firstFull[cell] = (ushort)(zone + 1);
      }
      else if (firstFull[cell] != zone + 1)
      {
        if (!moreFull.TryGetValue(cell, out var list))
        {
          moreFull[cell] = list = [];
        }

        if (!list.Contains(zone))
        {
          list.Add(zone);
        }
      }
    }

    /// <summary>True when an edge of the ring runs inside the part, not along one of its sides.</summary>
    private static bool HasInnerEdge(double[] ring, double x0, double y0, double x1, double y1)
    {
      var points = ring.Length / 2;
      for (int i = 0, j = points - 1; i < points; j = i++)
      {
        double xi = ring[2 * i], yi = ring[(2 * i) + 1], xj = ring[2 * j], yj = ring[(2 * j) + 1];
        var alongSide = (xi == xj && (xi == x0 || xi == x1)) || (yi == yj && (yi == y0 || yi == y1));
        if (!alongSide)
        {
          return true;
        }
      }

      return false;
    }

    private static bool Contains(List<double[]> rings, double x, double y)
    {
      var inside = false;
      foreach (var ring in rings)
      {
        var points = ring.Length / 2;
        for (int i = 0, j = points - 1; i < points; j = i++)
        {
          double xi = ring[2 * i], yi = ring[(2 * i) + 1], xj = ring[2 * j], yj = ring[(2 * j) + 1];
          if ((yi > y) != (yj > y) && x < ((xj - xi) * (y - yi) / (yj - yi)) + xi)
          {
            inside = !inside;
          }
        }
      }

      return inside;
    }

    /// <summary>
    /// Each ring clipped to one side of a line (Sutherland–Hodgman): x ≤ line (or ≥) for a vertical line, y ≤ line
    /// (or ≥) for a horizontal one. Points on the line are exact, so both sides meet on the same coordinates.
    /// </summary>
    private static List<double[]> Clip(List<double[]> rings, double line, bool vertical, bool keepBelow)
    {
      var clipped = new List<double[]>(rings.Count);
      var output = new List<double>();
      var axis = vertical ? 0 : 1;
      foreach (var ring in rings)
      {
        output.Clear();
        var points = ring.Length / 2;
        var previous = points - 1;
        var previousIn = keepBelow ? ring[(2 * previous) + axis] <= line : ring[(2 * previous) + axis] >= line;
        for (var current = 0; current < points; current++)
        {
          var value = ring[(2 * current) + axis];
          var currentIn = keepBelow ? value <= line : value >= line;
          if (currentIn != previousIn)
          {
            var from = ring[(2 * previous) + axis];
            var t = (line - from) / (value - from);
            var otherFrom = ring[(2 * previous) + 1 - axis];
            var other = otherFrom + (t * (ring[(2 * current) + 1 - axis] - otherFrom));
            Append(output, vertical ? line : other, vertical ? other : line);
          }

          if (currentIn)
          {
            Append(output, ring[2 * current], ring[(2 * current) + 1]);
          }

          previous = current;
          previousIn = currentIn;
        }

        if (output.Count >= 4 && output[0] == output[^2] && output[1] == output[^1])
        {
          output.RemoveRange(output.Count - 2, 2);
        }

        if (output.Count >= 6)
        {
          clipped.Add([.. output]);
        }
      }

      return clipped;
    }

    private static void Append(List<double> output, double x, double y)
    {
      if (output.Count >= 2 && output[^2] == x && output[^1] == y)
      {
        return;
      }

      output.Add(x);
      output.Add(y);
    }
  }
}
