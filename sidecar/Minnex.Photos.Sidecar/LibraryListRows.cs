// The library list row: the compact per-item values that list queries read for every minnex item of
// a result (engine contract 1.1): the aspect ratio after the user's turn, the tile flags, the file
// copy count, the tile colour, the capture precision and rough-date label, the source folder of the
// shown file copy, and the effective location with its source. With the facet index's ordering
// columns (capture key, id order, stack, cover score and capture rank) a row costs about 76 bytes,
// so the list columns of 1,000,000 minnex items stay under 100 MB.
//
// The rows are one array of 32-byte rows indexed by the minnex item's dense ordinal: a result lists
// its items in capture order, not ordinal order, so reading one item's values touches one row
// instead of one array per value. The library feed is their one writer; queries read them without
// a lock and see each value either before or after a change.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>What a tile shows about its minnex item besides the picture.</summary>
[Flags]
internal enum TileFlags : uint
{
  None = 0,
  Video = 1u << 0,

  /// <summary>A Live Photo motion clip or a video.</summary>
  Motion = 1u << 1,
  Raw = 1u << 2,
  ProRaw = 1u << 3,
  SlowMotion = 1u << 4,
  Scan = 1u << 5,

  /// <summary>Left out of the export by the user.</summary>
  LeftOut = 1u << 6,

  /// <summary>
  /// Shown blurred: flagged sensitive, or without a sensitivity assessment, which is drawn as a flagged photo is
  /// (<see cref="SensitivityVeil.Unchecked"/>). Bit 8 is not used.
  /// </summary>
  Blurred = 1u << 7,
  OriginalMissing = 1u << 9,

  /// <summary>The source folder of the shown file copy is not connected; set when a result is read.</summary>
  NotConnected = 1u << 10,
  InTheCloud = 1u << 11,
  HasUserIntent = 1u << 12,
  HasLocation = 1u << 13,

  /// <summary>The location was inferred from the items and records around the minnex item.</summary>
  InferredPlace = 1u << 14,

  /// <summary>Marked as a favourite by the user (or mapped from Apple Photos on import).</summary>
  Favorite = 1u << 15,
}

/// <summary>Codes of the capture precision in the list row and the grid index.</summary>
internal static class CapturePrecisionCodes
{
  public const byte Unknown = 0;
  public const byte Datetime = 1;
  public const byte Date = 2;
  public const byte Month = 3;
  public const byte Season = 4;
  public const byte Year = 5;
  public const byte Range = 6;
  public const byte About = 7;

  public static byte Of(string? precision) => precision switch
  {
    CapturePrecision.Datetime => Datetime,
    CapturePrecision.Date => Date,
    CapturePrecision.Month => Month,
    CapturePrecision.Season => Season,
    CapturePrecision.Year => Year,
    CapturePrecision.Range => Range,
    CapturePrecision.About => About,
    _ => Unknown,
  };

  public static string NameOf(byte code) => code switch
  {
    Datetime => CapturePrecision.Datetime,
    Date => CapturePrecision.Date,
    Month => CapturePrecision.Month,
    Season => CapturePrecision.Season,
    Year => CapturePrecision.Year,
    Range => CapturePrecision.Range,
    About => CapturePrecision.About,
    _ => CapturePrecision.Unknown,
  };

  /// <summary>True for a date known to the month or less: it has no day or time to show.</summary>
  public static bool IsRough(byte code) => code >= Month;
}

/// <summary>Codes of where an effective location came from.</summary>
internal static class LocationSourceCodes
{
  public const byte None = 0;
  public const byte Camera = 1;
  public const byte User = 2;
  public const byte Route = 3;
  public const byte Copy = 4;
  public const byte Visit = 5;
  public const byte Nearby = 6;
  public const byte Timeline = 7;
  public const byte CoarseTimeline = 8;

  public static string? NameOf(byte code) => code switch
  {
    Camera => "gps",
    User => "user",
    Route => "route",
    Copy => "copy",
    Visit => "visit",
    Nearby => "nearby",
    Timeline => "timeline",
    CoarseTimeline => "coarse_timeline",
    _ => null,
  };

  public static byte Of(string? name) => name switch
  {
    "gps" or "camera" => Camera,
    "user" => User,
    "route" => Route,
    "copy" => Copy,
    "visit" => Visit,
    "nearby" => Nearby,
    "timeline" => Timeline,
    "coarse_timeline" => CoarseTimeline,
    _ => None,
  };
}

/// <summary>The list row of one minnex item.</summary>
internal struct LibraryRow
{
  /// <summary>Width over height × 1,000, upright and after the user's turn; 0 when not known.</summary>
  public ushort Aspect;
  public TileFlags Flags;

  /// <summary>File copies without the ones that play a capture role (a Live Photo clip, a RAW source).</summary>
  public ushort Copies;

  /// <summary>The tile colour as 0xRRGGBB with bit 24 set, or 0 when the item has no colour yet.</summary>
  public uint Color;
  public byte Precision;
  public string? RoughLabel;
  public string? SourceFolderId;
  public float Latitude;
  public float Longitude;
  public byte LocationSource;

  public static LibraryRow Empty => new() { Latitude = float.NaN, Longitude = float.NaN };

  public readonly bool HasLocation => !float.IsNaN(Latitude) && !float.IsNaN(Longitude);

  public static uint ColorOf(int rgb) => 0x0100_0000u | ((uint)rgb & 0x00FF_FFFFu);
}

/// <summary>
/// Changes to list rows and stacks that one refresh makes. The feed writes each refreshed item's
/// row from the library records first; row sources then change the values they own.
/// </summary>
internal sealed class LibraryRowBatch
{
  private readonly Dictionary<int, int> positions = new();
  private readonly List<int> ordinals = new();
  private readonly List<LibraryRow> rows = new();

  internal Dictionary<int, (int StackId, float CoverScore)> Stacks { get; } = new();

  public int Count => ordinals.Count;

  internal IReadOnlyList<int> Ordinals => ordinals;

  /// <summary>The row of an item in this batch; an item not written yet starts empty.</summary>
  public ref LibraryRow Row(int ordinal)
  {
    if (!positions.TryGetValue(ordinal, out var position))
    {
      position = rows.Count;
      positions[ordinal] = position;
      ordinals.Add(ordinal);
      rows.Add(LibraryRow.Empty);
    }

    return ref CollectionsMarshal.AsSpan(rows)[position];
  }

  internal LibraryRow RowAt(int position) => rows[position];

  public void SetTileColor(int ordinal, int? rgb) => Row(ordinal).Color = rgb is { } value ? LibraryRow.ColorOf(value) : 0;

  /// <summary>Sets the flags in <paramref name="mask"/> to their values in <paramref name="values"/>.</summary>
  public void SetFlags(int ordinal, TileFlags mask, TileFlags values)
  {
    ref var row = ref Row(ordinal);
    row.Flags = (row.Flags & ~mask) | (values & mask);
  }

  /// <summary>Sets the effective location and its source; a source of <see cref="LocationSourceCodes.None"/> clears it.</summary>
  public void SetLocation(int ordinal, double latitude, double longitude, byte source)
  {
    ref var row = ref Row(ordinal);
    var known = source != LocationSourceCodes.None && double.IsFinite(latitude) && double.IsFinite(longitude);
    row.Latitude = known ? (float)latitude : float.NaN;
    row.Longitude = known ? (float)longitude : float.NaN;
    row.LocationSource = known ? source : LocationSourceCodes.None;
    row.Flags = known ? row.Flags | TileFlags.HasLocation : row.Flags & ~(TileFlags.HasLocation | TileFlags.InferredPlace);
    if (known && source is LocationSourceCodes.Route or LocationSourceCodes.Copy or LocationSourceCodes.Timeline or LocationSourceCodes.Visit
        or LocationSourceCodes.Nearby or LocationSourceCodes.CoarseTimeline)
    {
      row.Flags |= TileFlags.InferredPlace;
    }
    else
    {
      row.Flags &= ~TileFlags.InferredPlace;
    }
  }

  /// <summary>Puts an item in a stack (0 for none) with the score that makes it the stack's cover.</summary>
  public void SetStack(int ordinal, int stackId, float coverScore) => Stacks[ordinal] = (stackId, coverScore);
}

/// <summary>One stored list row: 32 bytes, so one row lies in one or two cache lines.</summary>
[StructLayout(LayoutKind.Sequential, Size = 32)]
internal struct StoredListRow
{
  public uint Flags;
  public uint Color;
  public float Latitude;
  public float Longitude;
  public ushort Aspect;
  public ushort Copies;

  /// <summary>The id of the rough-date label, 1 first; 0 is none.</summary>
  public ushort RoughLabel;

  /// <summary>The number of the source folder, 1 first; 0 is none.</summary>
  public ushort SourceFolder;
  public byte Precision;
  public byte LocationSource;

  public static StoredListRow Empty => new() { Latitude = float.NaN, Longitude = float.NaN };
}

/// <summary>The list rows of the minnex items in the library view.</summary>
internal sealed class LibraryListRows
{
  public const int ChunkSize = OrdinalBitmap.ChunkSize;

  /// <summary>The snapshot layout. A snapshot of another layout is not read; the rows are rebuilt. 3: a photo without an assessment carries the blurred flag of a flagged photo.</summary>
  public const int Format = 3;

  private static readonly int BytesPerRow = Unsafe.SizeOf<StoredListRow>();

  private readonly object labelGate = new();
  private readonly List<string> roughLabels = new();
  private readonly Dictionary<string, ushort> roughLabelIds = new(StringComparer.Ordinal);
  private readonly List<string> sourceFolders = new();
  private readonly Dictionary<string, ushort> sourceFolderIds = new(StringComparer.Ordinal);
  private volatile StoredListRow[] stored = Array.Empty<StoredListRow>();
  private long[] chunkStamps = Array.Empty<long>();
  private long stamp;
  private long savedStamp;
  private bool tablesChanged;

  /// <summary>The rough-date labels, id 1 first; 0 is none.</summary>
  public IReadOnlyList<string> RoughLabels
  {
    get
    {
      lock (labelGate)
      {
        return roughLabels.ToArray();
      }
    }
  }

  /// <summary>The source folders the rows name, id 1 first; 0 is none.</summary>
  public IReadOnlyList<string> SourceFolders
  {
    get
    {
      lock (labelGate)
      {
        return sourceFolders.ToArray();
      }
    }
  }

  public int Capacity => stored.Length;

  public ushort AspectOf(int ordinal) => RowOf(ordinal).Aspect;

  public TileFlags FlagsOf(int ordinal) => (TileFlags)RowOf(ordinal).Flags;

  public ushort CopiesOf(int ordinal) => RowOf(ordinal).Copies;

  public uint ColorOf(int ordinal) => RowOf(ordinal).Color;

  public byte PrecisionOf(int ordinal) => RowOf(ordinal).Precision;

  public ushort RoughLabelOf(int ordinal) => RowOf(ordinal).RoughLabel;

  public ushort SourceFolderOf(int ordinal) => RowOf(ordinal).SourceFolder;

  public byte LocationSourceOf(int ordinal) => RowOf(ordinal).LocationSource;

  /// <summary>The effective location, or false when the item has none.</summary>
  public bool TryLocation(int ordinal, out double latitude, out double longitude)
  {
    var row = RowOf(ordinal);
    if (float.IsNaN(row.Latitude) || float.IsNaN(row.Longitude))
    {
      latitude = longitude = double.NaN;
      return false;
    }

    latitude = row.Latitude;
    longitude = row.Longitude;
    return true;
  }

  /// <summary>The rows as they are now, indexed by ordinal, for one read of many rows.</summary>
  internal StoredListRow[] Snapshot => stored;

  /// <summary>
  /// Writes the batch's rows. Only the library feed calls it, so writes never race. With <paramref name="changed"/>,
  /// adds the items whose row differs from the one they had.
  /// </summary>
  public void Apply(LibraryRowBatch batch, ISet<int>? changed = null)
  {
    if (batch.Count == 0)
    {
      return;
    }

    var next = ++stamp;
    var max = batch.Ordinals.Max();
    EnsureCapacity(max + 1);
    var current = stored;
    for (var position = 0; position < batch.Count; position++)
    {
      var ordinal = batch.Ordinals[position];
      var row = batch.RowAt(position);
      var before = current[ordinal];
      current[ordinal] = new StoredListRow
      {
        Aspect = row.Aspect,
        Flags = (uint)row.Flags,
        Copies = row.Copies,
        Color = row.Color,
        Precision = row.Precision,
        RoughLabel = LabelId(row.RoughLabel),
        SourceFolder = SourceFolderId(row.SourceFolderId),
        Latitude = row.Latitude,
        Longitude = row.Longitude,
        LocationSource = row.LocationSource,
      };
      chunkStamps[ordinal / ChunkSize] = next;
      if (changed is not null && !Same(before, current[ordinal]))
      {
        changed.Add(ordinal);
      }
    }
  }

  private static bool Same(in StoredListRow a, in StoredListRow b) =>
      a.Flags == b.Flags && a.Color == b.Color && a.Latitude.Equals(b.Latitude) && a.Longitude.Equals(b.Longitude)
      && a.Aspect == b.Aspect && a.Copies == b.Copies && a.RoughLabel == b.RoughLabel && a.SourceFolder == b.SourceFolder
      && a.Precision == b.Precision && a.LocationSource == b.LocationSource;

  /// <summary>Clears the rows of items that left the view.</summary>
  public void Clear(IReadOnlyCollection<int> ordinals)
  {
    if (ordinals.Count == 0)
    {
      return;
    }

    var next = ++stamp;
    var current = stored;
    foreach (var ordinal in ordinals)
    {
      if ((uint)ordinal >= (uint)current.Length)
      {
        continue;
      }

      current[ordinal] = StoredListRow.Empty;
      chunkStamps[ordinal / ChunkSize] = next;
    }
  }

  /// <summary>The bytes the rows hold.</summary>
  public long MeasureMemory() => (long)Capacity * BytesPerRow;

  public static void EnsureSchema(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        CREATE TABLE IF NOT EXISTS library_row_state (
          id INTEGER PRIMARY KEY CHECK (id = 1),
          format INTEGER NOT NULL,
          lineage TEXT NOT NULL,
          rough_labels TEXT NOT NULL CHECK (json_valid(rough_labels)),
          source_folders TEXT NOT NULL CHECK (json_valid(source_folders))
        );
        CREATE TABLE IF NOT EXISTS library_row_chunks (
          chunk INTEGER PRIMARY KEY CHECK (chunk >= 0),
          rows BLOB NOT NULL
        );
        """;
    command.ExecuteNonQuery();
  }

  /// <summary>
  /// Saves the rows that changed since the last save of these rows; everything when the store holds
  /// rows of another index (another <paramref name="lineage"/>) or of another layout.
  /// </summary>
  public int Save(SqliteConnection connection, string lineage)
  {
    EnsureSchema(connection);
    string? storedLineage;
    using (var read = connection.CreateCommand())
    {
      read.CommandText = "SELECT lineage FROM library_row_state WHERE id = 1 AND format = $format;";
      read.Parameters.AddWithValue("$format", Format);
      storedLineage = read.ExecuteScalar() as string;
    }

    var full = !string.Equals(storedLineage, lineage, StringComparison.Ordinal);
    var saveStamp = stamp;
    var current = stored;
    var stamps = chunkStamps;
    var written = 0;
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    if (full)
    {
      command.CommandText = "DELETE FROM library_row_chunks;";
      command.ExecuteNonQuery();
    }

    if (full || tablesChanged)
    {
      string labels, folders;
      lock (labelGate)
      {
        labels = JsonSerializer.Serialize(roughLabels);
        folders = JsonSerializer.Serialize(sourceFolders);
        tablesChanged = false;
      }

      command.CommandText = """
          INSERT INTO library_row_state (id, format, lineage, rough_labels, source_folders) VALUES (1, $format, $lineage, $labels, $folders)
          ON CONFLICT (id) DO UPDATE SET format = excluded.format, lineage = excluded.lineage, rough_labels = excluded.rough_labels, source_folders = excluded.source_folders;
          """;
      command.Parameters.AddWithValue("$format", Format);
      command.Parameters.AddWithValue("$lineage", lineage);
      command.Parameters.AddWithValue("$labels", labels);
      command.Parameters.AddWithValue("$folders", folders);
      command.ExecuteNonQuery();
      command.Parameters.Clear();
    }

    command.CommandText = "INSERT INTO library_row_chunks (chunk, rows) VALUES ($chunk, $rows) ON CONFLICT (chunk) DO UPDATE SET rows = excluded.rows;";
    var chunkParameter = command.Parameters.Add("$chunk", SqliteType.Integer);
    var rowsParameter = command.Parameters.Add("$rows", SqliteType.Blob);
    for (var chunk = 0; chunk < stamps.Length; chunk++)
    {
      if (!full && stamps[chunk] <= savedStamp)
      {
        continue;
      }

      chunkParameter.Value = chunk;
      rowsParameter.Value = EncodeChunk(current, chunk);
      command.ExecuteNonQuery();
      written++;
    }

    transaction.Commit();
    savedStamp = saveStamp;
    return written;
  }

  /// <summary>The rows saved for <paramref name="lineage"/>, or null when the store holds none of it in this layout.</summary>
  public static LibraryListRows? Load(SqliteConnection connection, string lineage)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name IN ('library_row_state', 'library_row_chunks');";
    if (Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 2)
    {
      return null;
    }

    command.CommandText = "SELECT lineage, rough_labels, source_folders FROM library_row_state WHERE id = 1 AND format = $format;";
    command.Parameters.AddWithValue("$format", Format);
    var rows = new LibraryListRows();
    using (var reader = command.ExecuteReader())
    {
      if (!reader.Read() || !string.Equals(reader.GetString(0), lineage, StringComparison.Ordinal))
      {
        return null;
      }

      foreach (var label in JsonSerializer.Deserialize<string[]>(reader.GetString(1)) ?? Array.Empty<string>())
      {
        rows.LabelId(label);
      }

      foreach (var folder in JsonSerializer.Deserialize<string[]>(reader.GetString(2)) ?? Array.Empty<string>())
      {
        rows.SourceFolderId(folder);
      }
    }

    command.Parameters.Clear();
    command.CommandText = "SELECT chunk, rows FROM library_row_chunks ORDER BY chunk;";
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        var chunk = reader.GetInt32(0);
        rows.EnsureCapacity((chunk + 1) * ChunkSize);
        var bytes = (byte[])reader.GetValue(1);
        if (bytes.Length != ChunkSize * BytesPerRow)
        {
          return null;
        }

        bytes.CopyTo(MemoryMarshal.AsBytes(rows.stored.AsSpan(chunk * ChunkSize, ChunkSize)));
      }
    }

    rows.tablesChanged = false;
    return rows;
  }

  internal ushort LabelId(string? label)
  {
    if (label is null)
    {
      return 0;
    }

    lock (labelGate)
    {
      if (!roughLabelIds.TryGetValue(label, out var id))
      {
        if (roughLabels.Count >= ushort.MaxValue - 1)
        {
          return 0;
        }

        roughLabels.Add(label);
        id = (ushort)roughLabels.Count;
        roughLabelIds[label] = id;
        tablesChanged = true;
      }

      return id;
    }
  }

  private ushort SourceFolderId(string? sourceFolderId)
  {
    if (sourceFolderId is null)
    {
      return 0;
    }

    lock (labelGate)
    {
      if (!sourceFolderIds.TryGetValue(sourceFolderId, out var id))
      {
        if (sourceFolders.Count >= ushort.MaxValue - 1)
        {
          return 0;
        }

        sourceFolders.Add(sourceFolderId);
        id = (ushort)sourceFolders.Count;
        sourceFolderIds[sourceFolderId] = id;
        tablesChanged = true;
      }

      return id;
    }
  }

  private StoredListRow RowOf(int ordinal)
  {
    var current = stored;
    return (uint)ordinal < (uint)current.Length ? current[ordinal] : StoredListRow.Empty;
  }

  private void EnsureCapacity(int span)
  {
    var current = stored;
    if (span <= current.Length)
    {
      return;
    }

    var capacity = Math.Max(ChunkSize, current.Length);
    while (capacity < span)
    {
      capacity *= 2;
    }

    var grown = new StoredListRow[capacity];
    current.CopyTo(grown, 0);
    grown.AsSpan(current.Length).Fill(StoredListRow.Empty);
    Array.Resize(ref chunkStamps, capacity / ChunkSize);
    stored = grown;
  }

  private static byte[] EncodeChunk(StoredListRow[] source, int chunk)
  {
    if (!BitConverter.IsLittleEndian)
    {
      throw new PlatformNotSupportedException("List row snapshots are stored little-endian.");
    }

    return MemoryMarshal.AsBytes(source.AsSpan(chunk * ChunkSize, ChunkSize)).ToArray();
  }
}
