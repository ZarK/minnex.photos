using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Where the builds of the world map are: the list of builds and the address of each build's archive. The default is
/// the daily build of Protomaps.
/// </summary>
public sealed record MapServer(Uri Builds, Func<string, Uri> Archive)
{
  public static MapServer Protomaps { get; } = new(
      new Uri("https://build-metadata.protomaps.dev/builds.json"),
      build => new Uri($"https://build.protomaps.com/{build}.pmtiles"));

  private static readonly Regex BuildName = new(@"^(\d{8})\.pmtiles$", RegexOptions.CultureInvariant);

  /// <summary>The largest list of builds read.</summary>
  private const int LargestList = 4 * 1024 * 1024;

  /// <summary>The newest build the list names, such as 20261123.</summary>
  public async Task<string> NewestBuildAsync(HttpClient http, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(http);
    using var response = await http.GetAsync(Builds, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
    if (!response.IsSuccessStatusCode)
    {
      throw new HttpRequestException($"The map server's list of builds answered {(int)response.StatusCode}.");
    }

    var body = await OnlineBody.ReadAtMostAsync(response.Content, LargestList, cancellationToken).ConfigureAwait(false)
        ?? throw new InvalidDataException("The map server's list of builds is larger than a list of builds is.");
    using var list = JsonDocument.Parse(body);
    var newest = list.RootElement.ValueKind != JsonValueKind.Array
        ? null
        : list.RootElement.EnumerateArray()
            .Select(build => build.ValueKind == JsonValueKind.Object && build.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.String ? BuildName.Match(key.GetString()!) : Match.Empty)
            .Where(match => match.Success)
            .Select(match => match.Groups[1].Value)
            .Max(StringComparer.Ordinal);
    return newest ?? throw new InvalidDataException("The map server's list of builds names no build.");
  }
}

/// <summary>
/// A PMTiles archive on a map server, read by HTTP range requests: its header and root directory in one request, the leaf
/// directories the tiles asked for are in, and byte ranges of its tile data. A server that does not answer a range request
/// with exactly that range is refused, and so is a part or a directory larger than a map archive has.
/// </summary>
internal sealed class OnlineMapArchive
{
  private const int FirstRead = 16_384;

  /// <summary>The largest part of the archive one request reads: a run of tiles, a directory or the metadata.</summary>
  internal const int LargestPart = 16 * 1024 * 1024;

  /// <summary>The largest directory or metadata document once decompressed.</summary>
  internal const int LargestDecompressed = 64 * 1024 * 1024;

  private readonly HttpClient http;
  private readonly PmTilesEntry[] root;
  private readonly Dictionary<ulong, PmTilesEntry[]> leaves = new();

  private OnlineMapArchive(HttpClient http, Uri url, PmTilesHeader header, PmTilesEntry[] root)
  {
    this.http = http;
    Url = url;
    Header = header;
    this.root = root;
  }

  public Uri Url { get; }

  public PmTilesHeader Header { get; }

  public static async Task<OnlineMapArchive> OpenAsync(HttpClient http, Uri url, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(http);
    var first = await ReadAsync(http, url, 0, FirstRead, cancellationToken).ConfigureAwait(false);
    var header = PmTilesHeader.Parse(first) ?? throw new InvalidDataException("The map server's archive is not a PMTiles version 3 archive.");
    if (header.TileType != PmTilesHeader.TileTypeVector)
    {
      throw new InvalidDataException("The map server's archive is not a vector map.");
    }

    var rootBytes = header.RootDirectoryOffset + header.RootDirectoryLength <= FirstRead
        ? first.AsSpan((int)header.RootDirectoryOffset, (int)header.RootDirectoryLength).ToArray()
        : await ReadAsync(http, url, header.RootDirectoryOffset, header.RootDirectoryLength, cancellationToken).ConfigureAwait(false);
    return new OnlineMapArchive(http, url, header, PmTilesDirectory.Parse(PmTilesArchive.Decompress(rootBytes, header.InternalCompression, LargestDecompressed)));
  }

  /// <summary>The archive's metadata document (JSON).</summary>
  public async Task<string> ReadMetadataAsync(CancellationToken cancellationToken) => Header.MetadataLength == 0
      ? "{}"
      : Encoding.UTF8.GetString(PmTilesArchive.Decompress(
          await ReadAsync(http, Url, Header.MetadataOffset, Header.MetadataLength, cancellationToken).ConfigureAwait(false),
          Header.InternalCompression,
          LargestDecompressed));

  /// <summary>
  /// Where each tile of <paramref name="tileIds"/> is in the tile data, for the tiles the archive has. Each leaf directory
  /// is read once.
  /// </summary>
  public async Task<Dictionary<ulong, (ulong Offset, uint Length)>> LocateAsync(IReadOnlyList<ulong> tileIds, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(tileIds);
    var found = new Dictionary<ulong, (ulong Offset, uint Length)>(tileIds.Count);
    var waiting = new List<(PmTilesEntry[] Directory, List<ulong> Ids)> { (root, tileIds.ToList()) };
    for (var depth = 0; depth < PmTilesDirectory.MaxDepth && waiting.Count > 0; depth++)
    {
      var next = new Dictionary<ulong, (PmTilesEntry Leaf, List<ulong> Ids)>();
      foreach (var (directory, ids) in waiting)
      {
        foreach (var id in ids)
        {
          var (tile, leaf) = PmTilesDirectory.Look(directory, id);
          if (tile is { } stored)
          {
            found[id] = (stored.Offset, stored.Length);
          }
          else if (leaf is { } entry)
          {
            if (!next.TryGetValue(entry.Offset, out var group))
            {
              next[entry.Offset] = group = (entry, []);
            }

            group.Ids.Add(id);
          }
        }
      }

      waiting = [];
      foreach (var (leaf, ids) in next.Values)
      {
        waiting.Add((await LeafAsync(leaf, cancellationToken).ConfigureAwait(false), ids));
      }
    }

    return found;
  }

  /// <summary>Bytes of the tile data, from <paramref name="offset"/> into it.</summary>
  public Task<byte[]> ReadTileDataAsync(ulong offset, ulong length, CancellationToken cancellationToken) =>
      ReadAsync(http, Url, Header.TileDataOffset + offset, length, cancellationToken);

  private async Task<PmTilesEntry[]> LeafAsync(PmTilesEntry leaf, CancellationToken cancellationToken)
  {
    if (!leaves.TryGetValue(leaf.Offset, out var directory))
    {
      var bytes = await ReadAsync(http, Url, Header.LeafDirectoriesOffset + leaf.Offset, leaf.Length, cancellationToken).ConfigureAwait(false);
      leaves[leaf.Offset] = directory = PmTilesDirectory.Parse(PmTilesArchive.Decompress(bytes, Header.InternalCompression, LargestDecompressed));
    }

    return directory;
  }

  private static async Task<byte[]> ReadAsync(HttpClient http, Uri url, ulong offset, ulong length, CancellationToken cancellationToken)
  {
    if (length == 0 || length > LargestPart)
    {
      throw new InvalidDataException("A part of the map server's archive has a length that cannot be read.");
    }

    using var request = new HttpRequestMessage(HttpMethod.Get, url);
    request.Headers.Range = new RangeHeaderValue((long)offset, (long)(offset + length - 1));
    using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
    if (response.StatusCode != HttpStatusCode.PartialContent)
    {
      throw new HttpRequestException(response.IsSuccessStatusCode
          ? "The map server did not send the part of its archive that was asked for."
          : $"The map server answered {(int)response.StatusCode}.");
    }

    var range = response.Content.Headers.ContentRange;
    var total = range?.Length;
    if (range is null || range.From != (long)offset || (total is { } size && (ulong)size <= offset))
    {
      throw new InvalidDataException(OtherPart);
    }

    // A file shorter than the first read sends what it has.
    var wanted = total is { } end && (ulong)end < offset + length ? (ulong)end - offset : length;
    if (response.Content.Headers.ContentLength is { } declared && (ulong)declared != wanted)
    {
      throw new InvalidDataException(OtherPart);
    }

    var bytes = await OnlineBody.ReadAtMostAsync(response.Content, (int)wanted, cancellationToken).ConfigureAwait(false);
    if (bytes is null || (ulong)bytes.Length != wanted)
    {
      throw new InvalidDataException(OtherPart);
    }

    return bytes;
  }

  private const string OtherPart = "The map server sent another part of its archive than the one asked for.";
}

/// <summary>The body of an answer from a map server, read only as far as it is expected to go.</summary>
internal static class OnlineBody
{
  /// <summary>The body, or null when it is longer than <paramref name="most"/> bytes; a longer body is not read to its end.</summary>
  public static async Task<byte[]?> ReadAtMostAsync(HttpContent content, int most, CancellationToken cancellationToken)
  {
    await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
    var buffer = new byte[Math.Min(most, 1 << 16) + 1];
    using var body = new MemoryStream(Math.Min(most, 1 << 16));
    int read;
    while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
    {
      if (body.Length + read > most)
      {
        return null;
      }

      body.Write(buffer, 0, read);
    }

    return body.ToArray();
  }
}
