using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The areas a detailed map holds, each with the build of the world map it came from: <c>areas.json</c> beside the
/// archive. The photos in an area are named from that build.
/// </summary>
public sealed record DetailedAreas(IReadOnlyDictionary<MapCell, string> Builds)
{
  public const string FileName = "areas.json";

  /// <summary>The archive of a detailed map.</summary>
  public const string ArchiveName = "detail-z15.pmtiles";

  public static DetailedAreas Empty { get; } = new(new Dictionary<MapCell, string>());

  /// <summary>The areas in a folder; none when it has no readable list.</summary>
  public static DetailedAreas Read(string? folder)
  {
    var path = folder is null ? null : Path.Combine(folder, FileName);
    if (path is null || !File.Exists(path))
    {
      return Empty;
    }

    try
    {
      var builds = new Dictionary<MapCell, string>();
      foreach (var area in JsonNode.Parse(File.ReadAllText(path))?["areas"]?.AsArray() ?? [])
      {
        builds[new MapCell(area!["lat5"]!.GetValue<int>(), area["lon5"]!.GetValue<int>())] = area["build"]!.GetValue<string>();
      }

      return new DetailedAreas(builds);
    }
    catch (Exception ex) when (ex is JsonException or InvalidOperationException or NullReferenceException or FormatException or IOException)
    {
      return Empty;
    }
  }

  public void Write(string folder) => File.WriteAllText(
      Path.Combine(folder, FileName),
      new JsonObject
      {
        ["areas"] = new JsonArray(Builds.OrderBy(area => area.Key.Lat5).ThenBy(area => area.Key.Lon5)
            .Select(area => (JsonNode)new JsonObject { ["lat5"] = area.Key.Lat5, ["lon5"] = area.Key.Lon5, ["build"] = area.Value })
            .ToArray()),
      }.ToJsonString());
}

/// <summary>What a download of detailed map areas takes: the areas, the build, where their tiles are on the server and how many bytes they are.</summary>
internal sealed record MapExtractPlan(string Build, IReadOnlyList<MapCell> Cells, IReadOnlyDictionary<ulong, (ulong Offset, uint Length)> Tiles, long Bytes);

/// <summary>
/// An extract of the world map for areas around photos: the tiles of the areas the archive of earlier areas does not
/// hold yet, read from the map server in few large requests, joined with the tiles of the earlier areas into one new
/// archive. The server's archive is never read whole.
/// </summary>
internal static class MapExtract
{
  /// <summary>Tile ranges closer than this on the server are read in one request, gap included.</summary>
  private const long JoinGap = 64 * 1024;

  /// <summary>The most one request reads.</summary>
  private const long LargestRead = 8 * 1024 * 1024;

  public static async Task<MapExtractPlan> PlanAsync(OnlineMapArchive online, string build, IReadOnlyCollection<MapCell> cells, DetailedAreas held, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(online);
    var heldIds = new HashSet<ulong>(MapAreas.TileIds(held.Builds.Keys));
    var wanted = MapAreas.TileIds(cells).Where(id => !heldIds.Contains(id)).ToArray();
    var located = await online.LocateAsync(wanted, cancellationToken).ConfigureAwait(false);
    var bytes = located.Values.Distinct().Sum(range => (long)range.Length);
    return new MapExtractPlan(build, cells.ToArray(), located, bytes);
  }

  /// <summary>
  /// Downloads the plan's tiles and writes into <paramref name="folder"/> the archive of every area: the earlier areas'
  /// tiles from the archive in <paramref name="heldFolder"/>, the new ones from the server, and the list of the areas.
  /// </summary>
  /// <param name="progress">Told the bytes of tiles downloaded so far.</param>
  public static async Task WriteAsync(OnlineMapArchive online, MapExtractPlan plan, string? heldFolder, DetailedAreas held, string folder, Action<long> progress, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(online);
    ArgumentNullException.ThrowIfNull(plan);
    Directory.CreateDirectory(folder);
    var downloadPath = Path.Combine(folder, "tiles.download");
    var downloaded = await DownloadAsync(online, plan, downloadPath, progress, cancellationToken).ConfigureAwait(false);
    var metadata = await online.ReadMetadataAsync(cancellationToken).ConfigureAwait(false);

    var heldPath = heldFolder is null ? null : Path.Combine(heldFolder, DetailedAreas.ArchiveName);
    using var heldArchive = heldPath is not null && File.Exists(heldPath) ? PmTilesArchive.Open(heldPath) : null;
    if (heldArchive is not null && heldArchive.Header.TileCompression != online.Header.TileCompression)
    {
      throw new InvalidDataException("The map server's tiles are compressed otherwise than the detailed map of earlier areas.");
    }

    // Each tile with where its bytes are: in the earlier archive (held) or in the download.
    var tiles = new List<(ulong TileId, bool Held, ulong Offset, uint Length)>();
    if (heldArchive is not null)
    {
      foreach (var id in MapAreas.TileIds(held.Builds.Keys))
      {
        if (heldArchive.Locate(id) is { } stored)
        {
          tiles.Add((id, true, stored.Offset, stored.Length));
        }
      }
    }

    foreach (var (id, range) in plan.Tiles)
    {
      tiles.Add((id, false, (ulong)downloaded[range.Offset], range.Length));
    }

    tiles.Sort((a, b) => a.TileId.CompareTo(b.TileId));
    var contents = new Dictionary<(bool Held, ulong Offset), int>();
    var sources = new List<(bool Held, ulong Offset, uint Length)>();
    var entries = new List<(ulong TileId, int Content)>(tiles.Count);
    foreach (var tile in tiles)
    {
      if (!contents.TryGetValue((tile.Held, tile.Offset), out var content))
      {
        content = sources.Count;
        contents[(tile.Held, tile.Offset)] = content;
        sources.Add((tile.Held, tile.Offset, tile.Length));
      }

      entries.Add((tile.TileId, content));
    }

    var cells = held.Builds.Keys.Concat(plan.Cells).ToArray();
    var layout = new PmTilesLayout(
        PmTilesHeader.TileTypeVector,
        online.Header.TileCompression,
        MapAreas.MinZoom,
        MapAreas.MaxZoom,
        cells.Min(cell => cell.West),
        cells.Min(cell => cell.South),
        cells.Max(cell => cell.East),
        cells.Max(cell => cell.North));
    var archivePath = Path.Combine(folder, DetailedAreas.ArchiveName);
    var writing = archivePath + ".part";
    using (var download = File.OpenHandle(downloadPath, FileMode.Open, FileAccess.Read, FileShare.Read))
    {
      PmTilesWriter.Write(writing, layout, metadata, entries, sources.Select(source => source.Length).ToArray(), (index, stream) =>
      {
        var source = sources[index];
        if (source.Held)
        {
          stream.Write(heldArchive!.ReadTileData(source.Offset, source.Length));
        }
        else
        {
          var buffer = new byte[source.Length];
          if (RandomAccess.Read(download, buffer, (long)source.Offset) != buffer.Length)
          {
            throw new EndOfStreamException("The downloaded tiles end early.");
          }

          stream.Write(buffer);
        }
      });
    }

    File.Move(writing, archivePath, overwrite: true);
    var builds = new Dictionary<MapCell, string>(held.Builds);
    foreach (var cell in plan.Cells)
    {
      builds[cell] = plan.Build;
    }

    new DetailedAreas(builds).Write(folder);
    File.Delete(downloadPath);
  }

  /// <summary>The plan's tiles, each stored once in a file, by where they are on the server: their place in the file.</summary>
  private static async Task<Dictionary<ulong, long>> DownloadAsync(OnlineMapArchive online, MapExtractPlan plan, string path, Action<long> progress, CancellationToken cancellationToken)
  {
    var ranges = plan.Tiles.Values.Distinct().OrderBy(range => range.Offset).ToArray();
    var at = new Dictionary<ulong, long>(ranges.Length);
    long done = 0;
    await using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16, useAsync: true);
    for (var first = 0; first < ranges.Length;)
    {
      var start = ranges[first].Offset;
      var end = start + ranges[first].Length;
      var last = first;
      while (last + 1 < ranges.Length
          && (long)ranges[last + 1].Offset - (long)end <= JoinGap
          && (long)(ranges[last + 1].Offset + ranges[last + 1].Length - start) <= LargestRead)
      {
        last++;
        end = Math.Max(end, ranges[last].Offset + ranges[last].Length);
      }

      var bytes = await online.ReadTileDataAsync(start, end - start, cancellationToken).ConfigureAwait(false);
      for (var i = first; i <= last; i++)
      {
        at[ranges[i].Offset] = file.Position;
        await file.WriteAsync(bytes.AsMemory((int)(ranges[i].Offset - start), (int)ranges[i].Length), cancellationToken).ConfigureAwait(false);
        done += ranges[i].Length;
      }

      progress(done);
      first = last + 1;
    }

    return at;
  }
}
