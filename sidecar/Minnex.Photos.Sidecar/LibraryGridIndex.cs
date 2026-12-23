// The layout part of library.query: one compact ordered list of the result, as the grid, the
// scrubber and the header need it before anything is drawn (01 section 4.2). A header carries the
// totals, the sections of the grouping, the rough-date labels, the counts and the search; typed
// columns carry the members in display order with their day and rough-date label and, per tile, its
// run, cover, shape, flags, file copy count and colour. A request may ask for more columns: each
// member's time of day and date precision, each tile's section, and the day sections as columns
// (dayKey, dayFirstTile, dayTileCount, dayItemCount) instead of header JSON. No names, labels or URLs
// travel per item; those come with the tile window.
//
// The header's tag names what the index lays out (everything but the version and the counts), so a
// client that holds a grid with the same tag keeps it.
//
// Encodings: JSON with plain arrays, or a binary envelope for the grid: the four bytes "MXGI", a
// little-endian uint32 format version and header length, the header as UTF-8 JSON, then every
// column at an 8-byte aligned offset that the header's column list gives, so a reader takes typed
// array views of the bytes without parsing them.

using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

/// <summary>One typed column of the grid index, over the array that holds its values.</summary>
internal sealed class GridColumn
{
  public GridColumn(string name, string type, int count, Array values)
  {
    Name = name;
    Type = type;
    Count = count;
    Values = values;
  }

  public string Name { get; }

  /// <summary>uint8, uint16, int32, uint32 or float32.</summary>
  public string Type { get; }

  public int Count { get; }

  public Array Values { get; }

  /// <summary>The little-endian bytes of the values, without a copy.</summary>
  public ReadOnlySpan<byte> Bytes => Values switch
  {
    byte[] bytes => bytes,
    ushort[] values => MemoryMarshal.AsBytes(values.AsSpan()),
    int[] values => MemoryMarshal.AsBytes(values.AsSpan()),
    uint[] values => MemoryMarshal.AsBytes(values.AsSpan()),
    float[] values => MemoryMarshal.AsBytes(values.AsSpan()),
    _ => throw new InvalidOperationException($"Grid column '{Name}' holds values of an unknown type."),
  };
}

/// <summary>What a grid index is built with besides the query result.</summary>
/// <param name="Grouping">date, match, or the key of the grouping dimension.</param>
/// <param name="Connected">Per source folder number of the list rows (index 0 is none), whether it is connected on this host.</param>
/// <param name="Columns">The columns asked for beyond the default ones: time, precision, section and daySections.</param>
internal sealed record GridIndexContext(string Grouping, IReadOnlyList<bool> Connected, JsonObject? Search, IReadOnlySet<string>? Columns = null, JsonObject? Distance = null)
{
  public bool Wants(string column) => Columns?.Contains(column) == true;
}

/// <summary>The layout part of a library query result.</summary>
internal sealed class LibraryGridIndex
{
  public const string ContentType = "application/vnd.minnex.grid-index";
  public const int FormatVersion = 1;

  /// <summary>
  /// The most members a range of a parallel fill takes while there are processors for more ranges:
  /// a result of at most this many members fills its columns on one thread.
  /// </summary>
  private const int MembersPerRange = 1 << 17;

  /// <summary>Days of the date column count from this day; −1 is no date.</summary>
  public static readonly DateOnly DayZero = new(1800, 1, 1);

  private LibraryGridIndex(JsonObject header, IReadOnlyList<GridColumn> columns)
  {
    Header = header;
    Columns = columns;
  }

  public JsonObject Header { get; }

  public IReadOnlyList<GridColumn> Columns { get; }

  /// <summary>The same index with one more column of a byte per tile.</summary>
  public LibraryGridIndex With(string name, byte[] values) => new(Header, Columns.Append(Column(name, "uint8", values)).ToArray());

  private (byte[] Header, long Start, long Total)? layout;

  [MethodImpl(MethodImplOptions.AggressiveOptimization)]
  public static LibraryGridIndex Build(LibraryView view, LibraryQueryResult result, GridIndexContext context)
  {
    var rowLabels = view.Rows.RoughLabels;
    var memberCount = result.Members.Length;
    var tileCount = result.TileCount;
    var fill = new ColumnFill(view.Rows.Snapshot, result, context.Connected.ToArray());

    // The members of a result lie in capture order, so their rows are read at random: ranges of
    // tiles fill in parallel, each writing only its own positions.
    var rangeCount = Math.Clamp((memberCount + MembersPerRange - 1) / MembersPerRange, 1, Math.Min(8, Environment.ProcessorCount));
    var totals = new ColumnFill.Totals[rangeCount];
    using (view.Index.EnterRead())
    {
      fill.SortKeys = view.Index.SortKeys;
      if (rangeCount == 1)
      {
        totals[0] = fill.Fill(0, tileCount);
      }
      else
      {
        Parallel.For(0, rangeCount, range => totals[range] = fill.Fill((int)((long)tileCount * range / rangeCount), (int)((long)tileCount * (range + 1) / rangeCount)));
      }
    }

    var photos = 0;
    var videos = 0;
    var maxSize = 0u;
    var maxCover = 0u;
    var flagsSeen = 0u;
    var anyRough = false;
    foreach (var total in totals)
    {
      photos += total.Photos;
      videos += total.Videos;
      maxSize = Math.Max(maxSize, total.MaxSize);
      maxCover = Math.Max(maxCover, total.MaxCover);
      flagsSeen |= total.Flags;
      anyRough |= total.AnyRough;
    }

    // A minnex item shows once per group it is in: the counts line counts each one once.
    if (context.Grouping is not ("date" or "match" or "none"))
    {
      (photos, videos) = DistinctPhotosAndVideos(view, result.Members, fill.Rows);
    }

    // The rows name rough-date labels by the view's ids; the column names them by the header's
    // list, in the order they first appear.
    var roughKeys = new List<string>();
    if (anyRough)
    {
      var compactOf = new ushort[rowLabels.Count + 1];
      var roughLabels = fill.RoughLabels;
      for (var position = 0; position < roughLabels.Length; position++)
      {
        var id = roughLabels[position];
        if (id == 0)
        {
          continue;
        }

        if (id > rowLabels.Count)
        {
          roughLabels[position] = 0;
          continue;
        }

        if (compactOf[id] == 0)
        {
          roughKeys.Add(rowLabels[id - 1]);
          compactOf[id] = (ushort)roughKeys.Count;
        }

        roughLabels[position] = compactOf[id];
      }
    }

    var (sectionLists, sectionLevel, sectionCount, tileSections) = Sections(view, result, context);
    var dayColumns = context.Wants("daySections") && sectionLists.ContainsKey("days") ? DayColumns(result) : null;
    if (dayColumns is not null)
    {
      sectionLists.Remove("days");
    }

    var header = new JsonObject
    {
      ["format"] = FormatVersion,
      ["version"] = result.Version,
      ["itemCount"] = result.ItemCount,
      ["photoCount"] = photos,
      ["videoCount"] = videos,
      ["tileCount"] = tileCount,
      ["memberCount"] = memberCount,
      ["firstDate"] = result.FirstDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
      ["lastDate"] = result.LastDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
      ["grouping"] = context.Grouping,
      ["sectionLevel"] = sectionLevel,
      ["sections"] = sectionLists,
      ["roughLabels"] = new JsonArray(roughKeys.Select(key =>
      {
        var (shortLabel, longLabel) = EffectiveCaptureTime.LabelsOf(key);
        return (JsonNode?)new JsonObject { ["key"] = key, ["short"] = shortLabel, ["long"] = longLabel };
      }).ToArray()),
      ["counts"] = CountsJson(result.Counts),
    };
    if (context.Search is not null)
    {
      header["search"] = context.Search;
    }

    if (context.Distance is not null)
    {
      header["distance"] = context.Distance;
    }

    var columns = new List<GridColumn>
    {
      // Ordinals are never negative, so the result's own array is the uint32 column.
      new("members", "uint32", memberCount, result.Members),
      Narrowed("tileSize", fill.Sizes, maxSize),
      Narrowed("cover", fill.Covers, maxCover),
      Column("aspect", "uint16", fill.Aspects),
    };
    if (context.Wants("section"))
    {
      columns.Add(Narrowed("section", tileSections, (uint)Math.Max(0, sectionCount - 1)));
    }

    columns.Add(Narrowed("flags", fill.Flags, flagsSeen));
    columns.Add(Column("copies", "uint16", fill.Copies));
    columns.Add(Column("color", "uint32", fill.Colors));
    columns.Add(Column("date", "int32", fill.Days));
    if (context.Wants("time"))
    {
      columns.Add(Column("time", "int32", fill.Times));
    }

    if (context.Wants("precision"))
    {
      columns.Add(Column("precision", "uint8", fill.Precisions));
    }

    columns.Add(Column("roughLabel", "uint16", fill.RoughLabels));
    if (dayColumns is not null)
    {
      columns.AddRange(dayColumns);
    }

    if (result.Scores is { } scores)
    {
      columns.Add(Column("score", "float32", scores));
    }

    return new LibraryGridIndex(header, columns);
  }

  /// <summary>
  /// The tag of what the index lays out: a hash of the header without its version, counts and tag,
  /// and of every column. Two indexes with the same tag draw the same grid. Set in the header the
  /// first time it is asked for, before the index is written.
  /// </summary>
  public string Tag()
  {
    if (Header["tag"]?.GetValue<string>() is { } known)
    {
      return known;
    }

    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    var written = new ArrayBufferWriter<byte>();
    using (var writer = new Utf8JsonWriter(written))
    {
      writer.WriteStartObject();
      foreach (var (name, value) in Header)
      {
        if (name is "version" or "counts" or "tag")
        {
          continue;
        }

        writer.WritePropertyName(name);
        if (value is null)
        {
          writer.WriteNullValue();
        }
        else
        {
          value.WriteTo(writer);
        }
      }

      writer.WriteEndObject();
    }

    hash.AppendData(written.WrittenSpan);
    foreach (var column in Columns)
    {
      hash.AppendData(Encoding.UTF8.GetBytes($"\n{column.Name}:{column.Type}:{column.Count}\n"));
      hash.AppendData(column.Bytes);
    }

    var tag = Convert.ToHexStringLower(hash.GetHashAndReset())[..32];
    Header["tag"] = tag;
    layout = null;
    return tag;
  }

  /// <summary>The day key of the day section of minnex items without a date: no day, however early, has it.</summary>
  public const int NoDayKey = int.MinValue;

  /// <summary>
  /// The day sections as columns: each day's key (days from <see cref="DayZero"/>, negative before it,
  /// <see cref="NoDayKey"/> for no date), first tile, tile count and item count.
  /// </summary>
  private static GridColumn[] DayColumns(LibraryQueryResult result)
  {
    var sections = result.Sections.Where(section => section.Level == LibrarySectionLevel.Day).ToArray();
    var keys = new int[sections.Length];
    var firstTiles = new uint[sections.Length];
    var tileCounts = new uint[sections.Length];
    var itemCounts = new uint[sections.Length];
    var dayZero = DayZero.DayNumber;
    for (var position = 0; position < sections.Length; position++)
    {
      var section = sections[position];
      keys[position] = DateOnly.TryParseExact(section.Key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day.DayNumber - dayZero : NoDayKey;
      firstTiles[position] = (uint)section.FirstTile;
      tileCounts[position] = (uint)section.TileCount;
      itemCounts[position] = (uint)section.ItemCount;
    }

    return new[]
    {
      Column("dayKey", "int32", keys),
      Column("dayFirstTile", "uint32", firstTiles),
      Column("dayTileCount", "uint32", tileCounts),
      Column("dayItemCount", "uint32", itemCounts),
    };
  }

  /// <summary>The photos and videos among the distinct minnex items of the members, read in ordinal order.</summary>
  private static (int Photos, int Videos) DistinctPhotosAndVideos(LibraryView view, int[] members, StoredListRow[] rows)
  {
    var seen = new DenseOrdinalSet(Math.Max(view.Index.WordCount, DenseOrdinalSet.WordCountFor(members.Length == 0 ? 0 : members.Max() + 1)));
    foreach (var ordinal in members)
    {
      seen.Add(ordinal);
    }

    var photos = 0;
    var videos = 0;
    var words = seen.Words;
    for (var word = 0; word < words.Length; word++)
    {
      for (var bits = words[word]; bits != 0; bits &= bits - 1)
      {
        var ordinal = (word << 6) + BitOperations.TrailingZeroCount(bits);
        if (ordinal < rows.Length && ((TileFlags)rows[ordinal].Flags & TileFlags.Video) != 0)
        {
          videos++;
        }
        else
        {
          photos++;
        }
      }
    }

    return (photos, videos);
  }

  /// <summary>The sections of a result with their level, without the columns: what timeline segments read.</summary>
  public static (JsonObject Lists, string Level) SectionsOf(LibraryView view, LibraryQueryResult result, GridIndexContext context)
  {
    var (lists, level, _, _) = Sections(view, result, context);
    return (lists, level);
  }

  /// <summary>The binary envelope as one array; <see cref="WriteBinaryAsync"/> streams the same bytes.</summary>
  public byte[] ToBinary()
  {
    using var buffer = new MemoryStream();
    WriteBinaryAsync(buffer, CancellationToken.None).GetAwaiter().GetResult();
    return buffer.ToArray();
  }

  /// <summary>The length of the binary envelope.</summary>
  public long BinaryLength => Layout().Total;

  /// <summary>
  /// Writes the binary envelope: magic, version, header length, header, then each column at its
  /// aligned offset, through one small buffer.
  /// </summary>
  public async Task WriteBinaryAsync(Stream stream, CancellationToken cancellationToken)
  {
    var (headerBytes, start, _) = Layout();
    var buffer = ArrayPool<byte>.Shared.Rent(1 << 16);
    try
    {
      var prefix = new byte[12];
      Encoding.ASCII.GetBytes("MXGI").CopyTo(prefix, 0);
      BinaryPrimitives.WriteUInt32LittleEndian(prefix.AsSpan(4), FormatVersion);
      BinaryPrimitives.WriteUInt32LittleEndian(prefix.AsSpan(8), (uint)headerBytes.Length);
      await stream.WriteAsync(prefix, cancellationToken).ConfigureAwait(false);
      await stream.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);
      var written = 12L + headerBytes.Length;
      written = await PadAsync(stream, written, start, cancellationToken).ConfigureAwait(false);
      foreach (var column in Columns)
      {
        var length = column.Bytes.Length;
        for (var offset = 0; offset < length; offset += buffer.Length)
        {
          var count = Math.Min(buffer.Length, length - offset);
          column.Bytes.Slice(offset, count).CopyTo(buffer);
          await stream.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
        }

        written += length;
        written = await PadAsync(stream, written, Align(written), cancellationToken).ConfigureAwait(false);
      }
    }
    finally
    {
      ArrayPool<byte>.Shared.Return(buffer);
    }
  }

  private static async Task<long> PadAsync(Stream stream, long written, long to, CancellationToken cancellationToken)
  {
    if (to > written)
    {
      await stream.WriteAsync(new byte[to - written], cancellationToken).ConfigureAwait(false);
    }

    return to;
  }

  /// <summary>The header with its column offsets, where the columns start, and the envelope's length.</summary>
  private (byte[] Header, long Start, long Total) Layout()
  {
    if (layout is { } known)
    {
      return known;
    }

    // The header names the column offsets, which depend on the header's own length. The header is
    // written once; only the short column list after it is settled, starting from the offset right
    // after the header and growing until the list fits, and the header is padded with spaces up to
    // the columns.
    var written = new ArrayBufferWriter<byte>();
    using (var writer = new Utf8JsonWriter(written))
    {
      Header.WriteTo(writer);
    }

    var body = written.WrittenSpan[..^1];
    var start = Align(12L + body.Length);
    byte[] tail;
    while (true)
    {
      tail = Encoding.UTF8.GetBytes(",\"columns\":" + Descriptors(start).ToJsonString() + "}");
      var needed = Align(12L + body.Length + tail.Length);
      if (needed <= start)
      {
        break;
      }

      start = needed;
    }

    var headerBytes = new byte[start - 12];
    Array.Fill(headerBytes, (byte)' ');
    body.CopyTo(headerBytes);
    tail.CopyTo(headerBytes, body.Length);
    var total = start;
    foreach (var column in Columns)
    {
      total = Align(total + column.Bytes.Length);
    }

    layout = (headerBytes, start, total);
    return layout.Value;

    JsonArray Descriptors(long dataStart)
    {
      var list = new JsonArray();
      var at = dataStart;
      foreach (var column in Columns)
      {
        list.Add(new JsonObject { ["name"] = column.Name, ["type"] = column.Type, ["count"] = column.Count, ["offset"] = at, ["byteLength"] = column.Bytes.Length });
        at = Align(at + column.Bytes.Length);
      }

      return list;
    }
  }

  /// <summary>The JSON encoding: the header with the columns as plain arrays.</summary>
  public void WriteJson(Utf8JsonWriter writer)
  {
    writer.WriteStartObject();
    foreach (var (name, value) in Header)
    {
      writer.WritePropertyName(name);
      if (value is null)
      {
        writer.WriteNullValue();
      }
      else
      {
        value.WriteTo(writer);
      }
    }

    writer.WritePropertyName("columns");
    writer.WriteStartObject();
    foreach (var column in Columns)
    {
      writer.WritePropertyName(column.Name);
      writer.WriteStartArray();
      WriteValues(writer, column);
      writer.WriteEndArray();
    }

    writer.WriteEndObject();
    writer.WriteEndObject();
  }

  /// <summary>Reads a binary envelope back: the header and each column as raw bytes.</summary>
  public static (JsonObject Header, IReadOnlyDictionary<string, GridColumn> Columns) ReadBinary(ReadOnlySpan<byte> bytes)
  {
    if (bytes.Length < 12 || !bytes[..4].SequenceEqual("MXGI"u8))
    {
      throw new InvalidDataException("The bytes are not a grid index.");
    }

    var headerLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes[8..]);
    var header = JsonNode.Parse(bytes.Slice(12, headerLength))!.AsObject();
    var columns = new Dictionary<string, GridColumn>(StringComparer.Ordinal);
    foreach (var descriptor in header["columns"]!.AsArray())
    {
      var offset = descriptor!["offset"]!.GetValue<long>();
      var length = descriptor["byteLength"]!.GetValue<int>();
      if (offset % 8 != 0 || offset + length > bytes.Length)
      {
        throw new InvalidDataException("A grid index column lies outside the bytes or is not aligned.");
      }

      var name = descriptor["name"]!.GetValue<string>();
      columns[name] = new GridColumn(name, descriptor["type"]!.GetValue<string>(), descriptor["count"]!.GetValue<int>(), bytes.Slice((int)offset, length).ToArray());
    }

    return (header, columns);
  }

  /// <summary>The values of a column as integers or floats, for tests and the JSON encoding.</summary>
  public static double[] Values(GridColumn column) => column.Type switch
  {
    "uint8" => column.Bytes.ToArray().Select(value => (double)value).ToArray(),
    "uint16" => MemoryMarshal.Cast<byte, ushort>(column.Bytes).ToArray().Select(value => (double)value).ToArray(),
    "int32" => MemoryMarshal.Cast<byte, int>(column.Bytes).ToArray().Select(value => (double)value).ToArray(),
    "uint32" => MemoryMarshal.Cast<byte, uint>(column.Bytes).ToArray().Select(value => (double)value).ToArray(),
    "float32" => MemoryMarshal.Cast<byte, float>(column.Bytes).ToArray().Select(value => (double)value).ToArray(),
    _ => throw new InvalidDataException($"Unknown column type '{column.Type}'."),
  };

  private static (JsonObject Lists, string Level, int SectionCount, uint[] TileSections) Sections(LibraryView view, LibraryQueryResult result, GridIndexContext context)
  {
    var lists = new JsonObject();
    var tileSections = new uint[result.TileCount];
    string level;
    int count;
    switch (context.Grouping)
    {
      case "none":
        if (result.Sections.Count == 0)
        {
          level = "none";
          count = 0;
        }
        else
        {
          level = "groups";
          var sortGroups = result.Sections.Where(section => section.Level == LibrarySectionLevel.Group).ToArray();
          lists["groups"] = SectionList(sortGroups, section => section.Label ?? section.Key, _ => null);
          Assign(sortGroups, tileSections);
          count = sortGroups.Length;
        }
        break;
      case "date":
        level = "months";
        var rows = view.Rows.Snapshot;
        lists["years"] = SectionList(result.Sections.Where(section => section.Level == LibrarySectionLevel.Year), section => null, _ => null);
        var months = result.Sections.Where(section => section.Level == LibrarySectionLevel.Month).ToArray();
        lists["months"] = SectionList(months, _ => null, section => MonthKind(result, section, rows));
        lists["days"] = SectionList(result.Sections.Where(section => section.Level == LibrarySectionLevel.Day), _ => null, _ => null);
        Assign(months, tileSections);
        count = months.Length;
        break;
      case "match":
        level = "tiers";
        var tiers = result.Sections.Where(section => section.Level == LibrarySectionLevel.Tier).ToArray();
        lists["tiers"] = SectionList(tiers, section => section.Key switch { "best" => "Best matches", "good" => "Good matches", _ => "Also possible" }, _ => null);
        Assign(tiers, tileSections);
        count = tiers.Length;
        break;
      default:
        level = "groups";
        var groups = result.Sections.Where(section => section.Level == LibrarySectionLevel.Group).ToArray();
        var labels = new string[groups.Length];
        using (view.Index.EnterRead())
        {
          // One read of the tree for every group's label; the items without a value take the name of the missing-data value.
          var dimension = view.Index.DimensionOf(LibraryQueries.GroupDimensionOf(context.Grouping) ?? context.Grouping);
          var missingLabel = dimension?.Nodes.FirstOrDefault(node => node.Handle != 0 && !node.Removed && (node.Flags & FacetNodeFlags.Missing) != 0)?.Label;
          for (var index = 0; index < groups.Length; index++)
          {
            labels[index] = groups[index].Key == "none" ? missingLabel ?? "None" : dimension?.Find(groups[index].Key)?.Label ?? groups[index].Key;
          }
        }

        var positions = groups.Select((section, index) => (section, index)).ToDictionary(entry => entry.section, entry => entry.index);
        lists["groups"] = SectionList(groups, section => labels[positions[section]], _ => null);
        Assign(groups, tileSections);
        count = groups.Length;
        break;
    }

    return (lists, level, count, tileSections);
  }

  /// <summary>A month section whose members all have a date coarser than a month is a "month not known" section; undated is "noDate".</summary>
  private static string MonthKind(LibraryQueryResult result, LibrarySection section, StoredListRow[] rows)
  {
    if (section.Key == "none")
    {
      return "noDate";
    }

    var first = result.TileStarts[section.FirstTile];
    var end = result.TileStarts[section.FirstTile + section.TileCount];
    for (var position = first; position < end; position++)
    {
      var ordinal = result.Members[position];
      var precision = (uint)ordinal < (uint)rows.Length ? rows[ordinal].Precision : CapturePrecisionCodes.Unknown;
      if (precision is not (CapturePrecisionCodes.Season or CapturePrecisionCodes.Year or CapturePrecisionCodes.Range or CapturePrecisionCodes.About))
      {
        return "month";
      }
    }

    return "roughMonth";
  }

  private static JsonArray SectionList(IEnumerable<LibrarySection> sections, Func<LibrarySection, string?> label, Func<LibrarySection, string?> kind)
  {
    var list = new JsonArray();
    foreach (var section in sections)
    {
      var entry = new JsonObject
      {
        ["key"] = section.Key,
        ["firstTile"] = section.FirstTile,
        ["tileCount"] = section.TileCount,
        ["itemCount"] = section.ItemCount,
      };
      if (label(section) is { } text)
      {
        entry["label"] = text;
      }

      if (kind(section) is { } sectionKind)
      {
        entry["kind"] = sectionKind;
      }

      list.Add(entry);
    }

    return list;
  }

  private static void Assign(IReadOnlyList<LibrarySection> sections, uint[] tileSections)
  {
    for (var index = 0; index < sections.Count; index++)
    {
      var section = sections[index];
      Array.Fill(tileSections, (uint)index, section.FirstTile, section.TileCount);
    }
  }

  public static JsonObject CountsJson(IReadOnlyDictionary<string, FacetDimensionCounts> counts)
  {
    var json = new JsonObject();
    foreach (var (key, dimension) in counts)
    {
      var nodes = new JsonObject();
      foreach (var (node, count) in dimension.Nodes)
      {
        nodes[node] = count;
      }

      json[key] = new JsonObject { ["total"] = dimension.Total, ["nodes"] = nodes };
    }

    return json;
  }

  private static GridColumn Column<T>(string name, string type, T[] values) where T : struct =>
      new(name, type, values.Length, values);

  /// <summary>
  /// The per-member and per-tile columns of a result, filled from the list rows and the capture
  /// keys. Each range of tiles writes only the positions of its own tiles and members.
  /// </summary>
  private sealed class ColumnFill
  {
    private readonly int[] members;
    private readonly int[] tileStarts;
    private readonly int[] tileCovers;
    private readonly bool[] connected;

    public ColumnFill(StoredListRow[] rows, LibraryQueryResult result, bool[] connected)
    {
      Rows = rows;
      members = result.Members;
      tileStarts = result.TileStarts;
      tileCovers = result.TileCovers;
      this.connected = connected;
      // Every value is written by a range, so the arrays skip zeroing.
      Days = GC.AllocateUninitializedArray<int>(members.Length);
      Times = GC.AllocateUninitializedArray<int>(members.Length);
      Precisions = GC.AllocateUninitializedArray<byte>(members.Length);
      RoughLabels = GC.AllocateUninitializedArray<ushort>(members.Length);
      Sizes = GC.AllocateUninitializedArray<uint>(result.TileCount);
      Covers = GC.AllocateUninitializedArray<uint>(result.TileCount);
      Aspects = GC.AllocateUninitializedArray<ushort>(result.TileCount);
      Flags = GC.AllocateUninitializedArray<uint>(result.TileCount);
      Copies = GC.AllocateUninitializedArray<ushort>(result.TileCount);
      Colors = GC.AllocateUninitializedArray<uint>(result.TileCount);
    }

    public StoredListRow[] Rows { get; }

    /// <summary>The capture keys of the facet index; read while the caller holds its read lock.</summary>
    public long[] SortKeys { get; set; } = Array.Empty<long>();

    public int[] Days { get; }

    public int[] Times { get; }

    public byte[] Precisions { get; }

    /// <summary>The rough-date label ids of the rows until the build names them by the header's list.</summary>
    public ushort[] RoughLabels { get; }

    public uint[] Sizes { get; }

    public uint[] Covers { get; }

    public ushort[] Aspects { get; }

    public uint[] Flags { get; }

    public ushort[] Copies { get; }

    public uint[] Colors { get; }

    /// <summary>What a range adds to the header: photos and videos (counted per member), the largest run and cover position, every flag seen, and whether a rough label was seen.</summary>
    public readonly record struct Totals(int Photos, int Videos, uint MaxSize, uint MaxCover, uint Flags, bool AnyRough);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public Totals Fill(int fromTile, int toTile)
    {
      var rows = Rows;
      var sortKeys = SortKeys;
      var empty = StoredListRow.Empty;
      var dayZero = DayZero.DayNumber;
      var photos = 0;
      var videos = 0;
      var maxSize = 0u;
      var maxCover = 0u;
      var flagsSeen = 0u;
      var anyRough = false;
      for (var tile = fromTile; tile < toTile; tile++)
      {
        var first = tileStarts[tile];
        var end = tileStarts[tile + 1];
        for (var position = first; position < end; position++)
        {
          var ordinal = members[position];
          ref readonly var row = ref (uint)ordinal < (uint)rows.Length ? ref rows[ordinal] : ref empty;
          var key = (uint)ordinal < (uint)sortKeys.Length ? sortKeys[ordinal] : CaptureSortKey.Undated;
          var precision = row.Precision;
          Precisions[position] = precision;
          if (key == CaptureSortKey.Undated)
          {
            Days[position] = -1;
            Times[position] = -1;
          }
          else
          {
            var dayNumber = CaptureSortKey.DayNumberOf(key);
            Days[position] = dayNumber < dayZero ? -1 : dayNumber - dayZero;
            Times[position] = CaptureSortKey.IsDateOnly(key) || CapturePrecisionCodes.IsRough(precision)
                ? -1
                : (int)(key % (CaptureSortKey.DateOnlyMillisecond + 1L) / 1000);
          }

          RoughLabels[position] = row.RoughLabel;
          anyRough |= row.RoughLabel != 0;
          if (((TileFlags)row.Flags & TileFlags.Video) != 0)
          {
            videos++;
          }
          else
          {
            photos++;
          }
        }

        var size = (uint)(end - first);
        var coverPosition = (uint)tileCovers[tile];
        Sizes[tile] = size;
        Covers[tile] = coverPosition;
        maxSize = Math.Max(maxSize, size);
        maxCover = Math.Max(maxCover, coverPosition);
        var cover = members[first + (int)coverPosition];
        ref readonly var coverRow = ref (uint)cover < (uint)rows.Length ? ref rows[cover] : ref empty;
        var tileFlags = (TileFlags)coverRow.Flags;
        var folder = coverRow.SourceFolder;
        if (folder != 0 && folder < connected.Length && !connected[folder])
        {
          tileFlags |= TileFlags.NotConnected;
        }

        Aspects[tile] = coverRow.Aspect;
        Flags[tile] = (uint)tileFlags;
        flagsSeen |= (uint)tileFlags;
        Copies[tile] = coverRow.Copies;
        Colors[tile] = coverRow.Color;
      }

      return new Totals(photos, videos, maxSize, maxCover, flagsSeen, anyRough);
    }
  }

  /// <summary>A uint32 column sent as uint16 when every value fits.</summary>
  private static GridColumn Narrowed(string name, uint[] values, uint largest)
  {
    if (largest > ushort.MaxValue)
    {
      return Column(name, "uint32", values);
    }

    var narrow = GC.AllocateUninitializedArray<ushort>(values.Length);
    for (var index = 0; index < values.Length; index++)
    {
      narrow[index] = (ushort)values[index];
    }

    return Column(name, "uint16", narrow);
  }

  private static long Align(long value) => (value + 7) & ~7L;

  private static int Align(int value) => (value + 7) & ~7;

  private static void WriteValues(Utf8JsonWriter writer, GridColumn column)
  {
    switch (column.Type)
    {
      case "uint8":
        foreach (var value in column.Bytes)
        {
          writer.WriteNumberValue(value);
        }

        break;
      case "uint16":
        foreach (var value in MemoryMarshal.Cast<byte, ushort>(column.Bytes))
        {
          writer.WriteNumberValue(value);
        }

        break;
      case "int32":
        foreach (var value in MemoryMarshal.Cast<byte, int>(column.Bytes))
        {
          writer.WriteNumberValue(value);
        }

        break;
      case "uint32":
        foreach (var value in MemoryMarshal.Cast<byte, uint>(column.Bytes))
        {
          writer.WriteNumberValue(value);
        }

        break;
      default:
        foreach (var value in MemoryMarshal.Cast<byte, float>(column.Bytes))
        {
          writer.WriteNumberValue(value);
        }

        break;
    }
  }
}
