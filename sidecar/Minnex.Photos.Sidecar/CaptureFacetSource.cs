using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Feeds the Capture, Camera, Origin, File and Sources filter dimensions from the capture profile
/// of the revision each minnex item shows. A minnex item whose profile is not computed yet has no
/// Capture, Camera, Origin or Sources value; its File values come from the file itself (the format
/// from the extension, the file size, and the shape from the item's aspect ratio).
/// </summary>
internal sealed class CaptureFacetSource : IFacetSource
{
  public const string Capture = "capture";
  public const string Camera = "camera";
  public const string Origin = "origin";
  public const string File = "file";
  public const string Source = "source";

  private const int ChunkSize = 4096;

  /// <summary>Above this many pixel sizes in one fill, the notes are read with one pass over the library.</summary>
  private const int SizeQueriesPerFill = 200;

  private static readonly TimeSpan ActiveImportSizeCacheWindow = TimeSpan.FromSeconds(15);
  private static long profileMutationGeneration;

  private readonly object sizeCacheGate = new();
  private SizeCacheStamp? cachedSizeStamp;
  private DateTimeOffset cachedSizeAt;
  private Dictionary<(int Long, int Short), SizeCounts>? cachedSizeCounts;

  /// <summary>Marks stored capture profiles as changed so cached pixel-size notes recompute on the next read.</summary>
  internal static void NoteProfileMutation() => Interlocked.Increment(ref profileMutationGeneration);

  private readonly record struct SizeCacheStamp(
      string DataSource,
      long SightStamp,
      long MaxOrdinal,
      long DbLength,
      long DbWriteTicks,
      long WalLength,
      long WalWriteTicks,
      long MutationGeneration,
      long TotalChanges);

  public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } = new[]
  {
    new FacetDimensionDefinition(Capture, "Capture", "Capture", FacetDimensionKind.Grouped, FacetDimensionOptions.MultiValued, FacetPresentation.Glyphs),
    new FacetDimensionDefinition(Camera, "Camera", "Camera", FacetDimensionKind.Grouped, FacetDimensionOptions.MultiValued),
    new FacetDimensionDefinition(Origin, "Origin", "Origin", FacetDimensionKind.Hierarchy),
    new FacetDimensionDefinition(File, "File", "File", FacetDimensionKind.Grouped, FacetDimensionOptions.MultiValued | FacetDimensionOptions.CollapsedByDefault),
    new FacetDimensionDefinition(Source, "Sources", "Source", FacetDimensionKind.Hierarchy, FacetDimensionOptions.CollapsedByDefault),
  };

  public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(batch);
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(items);
    var rows = new List<(FacetItem Item, CaptureFacetRow? Row)>(items.Count);
    for (var start = 0; start < items.Count; start += ChunkSize)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var chunk = items.Skip(start).Take(ChunkSize).ToArray();
      var read = ReadRows(connection, chunk.Select(item => item.MinnexItemId));
      rows.AddRange(chunk.Select(item => (item, read.GetValueOrDefault(item.MinnexItemId))));
    }

    var sizes = rows
        .Select(entry => entry.Row?.PixelSize)
        .OfType<(int Long, int Short)>()
        .Distinct()
        .ToArray();
    var notes = ReadSizeNotes(connection, sizes, cancellationToken);
    var nodes = new NodeSet(batch);
    foreach (var (item, row) in rows)
    {
      batch.SetLeaves(item.Ordinal, Capture, row is null ? Array.Empty<string>() : CaptureLeaves(row, nodes));
      batch.SetLeaves(item.Ordinal, Camera, row is null ? Array.Empty<string>() : CameraLeaves(row, nodes));
      batch.SetLeaves(item.Ordinal, Origin, row is null ? Array.Empty<string>() : OriginLeaves(row, nodes));
      batch.SetLeaves(item.Ordinal, File, row is null ? Array.Empty<string>() : FileLeaves(row, nodes, notes));
      batch.SetLeaves(item.Ordinal, Source, row is null ? Array.Empty<string>() : SourceLeaves(row, nodes));
    }
  }

  // ---------------------------------------------------------------- capture

  /// <summary>Photo modes, then video modes, as the Capture dimension lists them: mode id, label.</summary>
  internal static readonly (string Group, string Label, (string Mode, string Label)[] Modes)[] CaptureGroups =
  {
    ("photo_modes", "Photo modes", new[]
    {
      (LiveMode, "Live Photos"), (CaptureModes.Motion, "Motion photos"), (CaptureModes.Portrait, "Portrait"), (CaptureModes.Night, "Night"),
      (CaptureModes.Hdr, "HDR"), (CaptureModes.HdrDisplay, "HDR display"), (CaptureModes.Panorama, "Panorama"), (CaptureModes.Macro, "Macro"), (CaptureModes.LongExposure, "Long exposure"),
      (CaptureModes.Flash, "Flash"), (CaptureModes.ProRaw, "ProRAW"), (CaptureModes.Raw, "RAW"), (CaptureModes.Spatial, "Spatial"),
    }),
    ("video_modes", "Video modes", new[]
    {
      (CaptureModes.SlowMotion, "Slo-mo"), (CaptureModes.TimeLapse, "Time-lapse"), (CaptureModes.Cinematic, "Cinematic"),
      (CaptureModes.ScreenRecording, "Screen recordings"), (CaptureModes.HighFrameRate, "60 fps"), (CaptureModes.Uhd, "4K"),
    }),
  };

  /// <summary>The mode id of a minnex item that holds a still and a clip paired as one Live Photo.</summary>
  public const string LiveMode = "live";

  public static string ModeNode(string mode) => $"capture:mode:{mode}";

  /// <summary>
  /// The modes of a minnex item in the order the photo view lists them: Live Photos when it holds a
  /// paired clip, then a motion photo, then its canonical copy's other modes.
  /// </summary>
  internal static IReadOnlyList<string> ModesOf(long modeBits, bool live)
  {
    var modes = new List<string>();
    if (live)
    {
      modes.Add(LiveMode);
    }

    var own = CaptureProfileStore.ModesOf(modeBits);
    modes.AddRange(own.Where(mode => mode == CaptureModes.Motion));
    modes.AddRange(own.Where(mode => mode != CaptureModes.Motion));
    return modes;
  }

  private static IEnumerable<string> CaptureLeaves(CaptureFacetRow row, NodeSet nodes)
  {
    if (!row.Classified)
    {
      yield break;
    }

    foreach (var mode in ModesOf(row.Modes, row.Live))
    {
      for (var groupIndex = 0; groupIndex < CaptureGroups.Length; groupIndex++)
      {
        var (group, groupLabel, modes) = CaptureGroups[groupIndex];
        var modeIndex = Array.FindIndex(modes, entry => entry.Mode == mode);
        if (modeIndex < 0)
        {
          continue;
        }

        var groupId = $"capture:{group}";
        nodes.Upsert(Capture, new FacetNodeSpec(groupId, groupLabel, Order: groupIndex));
        nodes.Upsert(Capture, new FacetNodeSpec(ModeNode(mode), modes[modeIndex].Label, groupId, modeIndex));
        yield return ModeNode(mode);
      }
    }
  }

  // ---------------------------------------------------------------- camera

  private static readonly (string Id, string Label)[] CameraGroups = { ("camera:side", "Side"), ("camera:lens", "Lens"), ("camera:zoom", "Zoom") };

  internal static readonly IReadOnlyDictionary<string, (string Id, string Label, int Order)> LensClasses = new Dictionary<string, (string, string, int)>(StringComparer.Ordinal)
  {
    [CaptureProfiles.UltraWide] = ("camera:lens:ultrawide", "Ultra wide", 0),
    [CaptureProfiles.Main] = ("camera:lens:main", "Main", 1),
    [CaptureProfiles.Telephoto] = ("camera:lens:tele", "Telephoto", 2),
  };

  private static readonly double[] ZoomSteps = { 0.5, 1, 2, 3, 5, 10 };

  public static string ZoomNode(double zoom) => $"camera:zoom:{CaptureProfileStore.FormatZoom(zoom)}";

  private static IEnumerable<string> CameraLeaves(CaptureFacetRow row, NodeSet nodes)
  {
    if (row.Side is CaptureProfiles.Front or CaptureProfiles.Back)
    {
      nodes.Upsert(Camera, new FacetNodeSpec(CameraGroups[0].Id, CameraGroups[0].Label, Order: 0));
      var back = row.Side == CaptureProfiles.Back;
      var id = back ? "camera:side:back" : "camera:side:front";
      nodes.Upsert(Camera, new FacetNodeSpec(id, back ? "Back camera" : "Front camera", CameraGroups[0].Id, back ? 0 : 1));
      yield return id;
    }

    if (row.LensClass is { } lensClass && LensClasses.TryGetValue(lensClass, out var lens))
    {
      nodes.Upsert(Camera, new FacetNodeSpec(CameraGroups[1].Id, CameraGroups[1].Label, Order: 1));
      nodes.Upsert(Camera, new FacetNodeSpec(lens.Id, lens.Label, CameraGroups[1].Id, lens.Order));
      yield return lens.Id;
    }
    else if (row.LensName is { } lensName)
    {
      nodes.Upsert(Camera, new FacetNodeSpec(CameraGroups[1].Id, CameraGroups[1].Label, Order: 1));
      var id = $"camera:lens:name:{lensName}";
      nodes.Upsert(Camera, new FacetNodeSpec(id, lensName, CameraGroups[1].Id, LensClasses.Count));
      yield return id;
    }

    if (row.ZoomStep is { } zoom)
    {
      nodes.Upsert(Camera, new FacetNodeSpec(CameraGroups[2].Id, CameraGroups[2].Label, Order: 2, Flags: FacetNodeFlags.OrderedChildren));
      var index = Array.IndexOf(ZoomSteps, zoom);
      nodes.Upsert(Camera, new FacetNodeSpec(ZoomNode(zoom), zoom >= 10 ? "10× and closer" : $"{CaptureProfileStore.FormatZoom(zoom)}×", CameraGroups[2].Id, index < 0 ? ZoomSteps.Length : index));
      yield return ZoomNode(zoom);
    }
  }

  // ---------------------------------------------------------------- origin

  internal static readonly (string Kind, string Label)[] Origins =
  {
    (CaptureOrigins.Camera, "From a camera"), (CaptureOrigins.Screenshot, "Screenshots"), (CaptureOrigins.Social, "Saved from apps"),
    (CaptureOrigins.Scan, "Scanned"), (CaptureOrigins.None, "No camera data"),
  };

  private static IEnumerable<string> OriginLeaves(CaptureFacetRow row, NodeSet nodes)
  {
    if (row.OriginKind is not { } kind)
    {
      yield break;
    }

    var index = Array.FindIndex(Origins, origin => origin.Kind == kind);
    var kindId = $"origin:{kind}";
    nodes.Upsert(Origin, new FacetNodeSpec(kindId, index < 0 ? kind : Origins[index].Label, Order: index < 0 ? Origins.Length : index));
    if (row.OriginApp is { } app)
    {
      var appId = $"origin:{kind}:{app}";
      nodes.Upsert(Origin, new FacetNodeSpec(appId, app, kindId));
      yield return appId;
    }
    else
    {
      yield return kindId;
    }
  }

  // ---------------------------------------------------------------- source

  internal static readonly (string Kind, string Label)[] SourceKinds =
  {
    ("phone", "Phones"), ("camera", "Cameras"), ("action", "Action cameras"), ("scan", "Scans"), ("tablet", "Tablets and iPods"), ("other", "Other"),
  };

  private static IEnumerable<string> SourceLeaves(CaptureFacetRow row, NodeSet nodes)
  {
    if (row.SourceKey is not { } key || row.SourceKind is not { } kind)
    {
      yield break;
    }

    var index = Array.FindIndex(SourceKinds, entry => entry.Kind == kind);
    var kindId = $"source:{kind}";
    nodes.Upsert(Source, new FacetNodeSpec(kindId, index < 0 ? kind : SourceKinds[index].Label, Order: index < 0 ? SourceKinds.Length : index));
    var id = $"source:{kind}:{key}";
    nodes.Upsert(Source, new FacetNodeSpec(id, key, kindId));
    yield return id;
  }

  // ---------------------------------------------------------------- file

  /// <summary>Format labels by family; a family not listed is labelled with its id in capitals.</summary>
  internal static readonly IReadOnlyDictionary<string, string> FormatLabels = new Dictionary<string, string>(StringComparer.Ordinal)
  {
    ["jpeg"] = "JPEG", ["heic"] = "HEIC", ["png"] = "PNG", ["tiff"] = "TIFF", ["webp"] = "WebP", ["gif"] = "GIF", ["bmp"] = "BMP",
    ["avif"] = "AVIF", ["jxl"] = "JPEG XL", ["psd"] = "Photoshop",
    ["dng"] = "DNG", ["cr2"] = "Canon CR2", ["cr3"] = "Canon CR3", ["crw"] = "Canon CRW", ["nef"] = "Nikon NEF", ["arw"] = "Sony ARW",
    ["raf"] = "Fujifilm RAF", ["orf"] = "Olympus ORF", ["rw2"] = "Panasonic RW2", ["pef"] = "Pentax PEF", ["srw"] = "Samsung SRW",
    ["3fr"] = "Hasselblad 3FR",
    ["mov"] = "MOV", ["mp4"] = "MP4", ["3gp"] = "3GP", ["avi"] = "AVI", ["mkv"] = "MKV", ["webm"] = "WebM", ["mts"] = "AVCHD",
    ["wmv"] = "WMV", ["mpg"] = "MPEG",
  };

  /// <summary>Pixel sizes (long × short) that say where a file came from.</summary>
  internal static readonly IReadOnlyDictionary<string, string> KnownSizes = new Dictionary<string, string>(StringComparer.Ordinal)
  {
    ["1080x1080"] = "Instagram square", ["1350x1080"] = "Instagram portrait", ["1080x566"] = "Instagram landscape", ["1080x608"] = "Instagram landscape",
    ["612x612"] = "Early Instagram", ["640x640"] = "Instagram 2012–2015", ["1920x1080"] = "Full HD", ["1280x720"] = "HD", ["3840x2160"] = "4K",
    ["1600x1200"] = "WhatsApp", ["1280x960"] = "WhatsApp, older", ["960x720"] = "Facebook, older", ["720x720"] = "Facebook", ["960x960"] = "Facebook",
    ["2048x1536"] = "Facebook high resolution", ["1200x675"] = "Twitter", ["1200x1200"] = "Twitter", ["400x400"] = "Profile picture", ["320x320"] = "Profile picture",
    ["150x150"] = "Profile picture", ["2796x1290"] = "iPhone Pro Max screen", ["2556x1179"] = "iPhone Pro screen", ["2532x1170"] = "iPhone screen",
    ["2778x1284"] = "iPhone Pro Max screen", ["2436x1125"] = "iPhone X screen", ["2208x1242"] = "iPhone Plus screen", ["1334x750"] = "iPhone screen",
    ["1136x640"] = "iPhone 5 screen", ["960x640"] = "iPhone 4 screen", ["2732x2048"] = "iPad Pro screen", ["2560x1600"] = "MacBook screen",
    ["2880x1800"] = "MacBook Pro screen", ["1366x768"] = "Laptop screen", ["1280x800"] = "Laptop screen", ["1440x900"] = "MacBook Air screen",
  };

  /// <summary>Megapixel tiers: id, label, exclusive upper bound.</summary>
  internal static readonly (string Id, string Label, double Below)[] ResolutionTiers =
  {
    ("tiny", "Under 0.3 MP", 0.3), ("small", "0.3–1 MP", 1), ("sd", "1–2 MP", 2), ("hd", "2–4 MP", 4), ("fhd", "4–8 MP", 8),
    ("uhd", "8–16 MP", 16), ("high", "16–50 MP", 50), ("ultra", "50 MP and up", double.PositiveInfinity),
  };

  /// <summary>Aspect ratios (long over short) and their labels for landscape.</summary>
  private static readonly (string Id, double Ratio, string Label)[] Ratios =
  {
    ("4/3", 4.0 / 3, "4:3"), ("3/2", 1.5, "3:2"), ("16/9", 16.0 / 9, "16:9"), ("5/4", 1.25, "5:4"), ("2/1", 2, "2:1"), ("19.5/9", 19.5 / 9, "19.5:9"),
  };

  private static readonly (string Id, string Label, long Below)[] FileSizes =
  {
    ("file:bytes:1", "Under 500 KB", 500_000), ("file:bytes:2", "0.5–2 MB", 2_000_000), ("file:bytes:3", "2–5 MB", 5_000_000),
    ("file:bytes:4", "5–20 MB", 20_000_000), ("file:bytes:5", "20 MB and up", long.MaxValue),
  };

  private static readonly (string Id, string Label, double Below)[] VideoLengths =
  {
    ("file:length:1", "Under 10 seconds", 10), ("file:length:2", "10 seconds to a minute", 60), ("file:length:3", "1–5 minutes", 300),
    ("file:length:4", "5 minutes and longer", double.PositiveInfinity),
  };

  private static readonly (string Id, string Label)[] FileGroups =
  {
    ("file:format", "Format"), ("file:resolution", "Resolution"), ("file:shape", "Shape"), ("file:size", "File size"), ("file:length", "Video length"),
  };

  public static string PixelSizeNode((int Long, int Short) size) => $"file:pixels:{size.Long}x{size.Short}";

  /// <summary>The resolution tier of a pixel size, by megapixels (not rounded), upper bounds exclusive.</summary>
  internal static int ResolutionTier(int width, int height)
  {
    var megapixels = (double)width * height / 1_000_000;
    return Array.FindIndex(ResolutionTiers, tier => megapixels < tier.Below);
  }

  /// <summary>
  /// The shape of a width and height: Panorama at a ratio of 2.3 or more, Square within 3%, else
  /// Landscape or Portrait with the first ratio within 2.5%, or Other.
  /// </summary>
  internal static (string Id, string Label, string? Parent, string? ParentLabel, int Order) Shape(double width, double height)
  {
    var ratio = Math.Max(width, height) / Math.Min(width, height);
    if (ratio >= 2.3)
    {
      return ("file:shape:panorama", "Panorama", null, null, 3);
    }

    if (Math.Abs(ratio - 1) <= 0.03)
    {
      return ("file:shape:square", "Square", null, null, 2);
    }

    var landscape = width > height;
    var orientation = landscape ? "landscape" : "portrait";
    var parent = $"file:shape:{orientation}";
    var parentLabel = landscape ? "Landscape" : "Portrait";
    var index = Array.FindIndex(Ratios, entry => Math.Abs(ratio - entry.Ratio) / entry.Ratio <= 0.025);
    if (index < 0)
    {
      return ($"file:ratio:{orientation}:other", "Other", parent, parentLabel, Ratios.Length);
    }

    var label = Ratios[index].Label;
    if (!landscape)
    {
      var parts = label.Split(':');
      label = $"{parts[1]}:{parts[0]}";
    }

    return ($"file:ratio:{orientation}:{Ratios[index].Id}", label, parent, parentLabel, index);
  }

  private static IEnumerable<string> FileLeaves(CaptureFacetRow row, NodeSet nodes, IReadOnlyDictionary<(int Long, int Short), string?> notes)
  {
    // Format: photos and videos, then the format; RAW formats sit together under photos.
    nodes.Upsert(File, new FacetNodeSpec(FileGroups[0].Id, FileGroups[0].Label, Order: 0));
    var (family, kind) = row.Format is { } format ? (format, row.FormatKind!) : CaptureProfiles.FormatOf(row.FileFormat);
    var video = kind == CaptureProfiles.VideoKind;
    string kindId;
    if (video)
    {
      kindId = "file:kind:video";
      nodes.Upsert(File, new FacetNodeSpec(kindId, "Videos", FileGroups[0].Id, 1));
    }
    else
    {
      nodes.Upsert(File, new FacetNodeSpec("file:kind:photo", "Photos", FileGroups[0].Id, 0));
      kindId = "file:kind:photo";
      if (kind == CaptureProfiles.RawKind)
      {
        kindId = "file:kind:raw";
        nodes.Upsert(File, new FacetNodeSpec(kindId, "RAW", "file:kind:photo", int.MaxValue));
      }
    }

    var formatId = $"file:format:{family}";
    nodes.Upsert(File, new FacetNodeSpec(formatId, FormatLabels.GetValueOrDefault(family) ?? family.ToUpperInvariant(), kindId));
    yield return formatId;

    // Resolution: megapixel tiers, then the exact pixel sizes with a note.
    if (row.PixelSize is { } size)
    {
      var tier = ResolutionTier(size.Long, size.Short);
      var tierId = $"file:res:{ResolutionTiers[tier].Id}";
      nodes.Upsert(File, new FacetNodeSpec(FileGroups[1].Id, FileGroups[1].Label, Order: 1, Flags: FacetNodeFlags.OrderedChildren));
      nodes.Upsert(File, new FacetNodeSpec(tierId, ResolutionTiers[tier].Label, FileGroups[1].Id, tier));
      var id = PixelSizeNode(size);
      nodes.Upsert(File, new FacetNodeSpec(id, $"{size.Long} × {size.Short}", tierId, Note: notes.GetValueOrDefault(size)));
      yield return id;
    }

    // Shape: from the size after orientation and the user's turn, else the item's aspect ratio.
    var (width, height) = row.Width is { } w && row.Height is { } h ? ((double)w, (double)h) : row.AspectRatio is { } aspect ? (aspect, 1d) : (0d, 0d);
    if (width > 0 && height > 0)
    {
      if (row.QuarterTurns % 2 == 1)
      {
        (width, height) = (height, width);
      }

      var shape = Shape(width, height);
      nodes.Upsert(File, new FacetNodeSpec(FileGroups[2].Id, FileGroups[2].Label, Order: 2));
      if (shape.Parent is { } parent)
      {
        nodes.Upsert(File, new FacetNodeSpec(parent, shape.ParentLabel!, FileGroups[2].Id, parent.EndsWith("landscape", StringComparison.Ordinal) ? 0 : 1));
        nodes.Upsert(File, new FacetNodeSpec(shape.Id, shape.Label, parent, shape.Order));
      }
      else
      {
        nodes.Upsert(File, new FacetNodeSpec(shape.Id, shape.Label, FileGroups[2].Id, shape.Order));
      }

      yield return shape.Id;
    }

    // File size of the canonical copy.
    var sizeIndex = Array.FindIndex(FileSizes, band => row.FileSize < band.Below);
    nodes.Upsert(File, new FacetNodeSpec(FileGroups[3].Id, FileGroups[3].Label, Order: 3, Flags: FacetNodeFlags.OrderedChildren));
    nodes.Upsert(File, new FacetNodeSpec(FileSizes[sizeIndex].Id, FileSizes[sizeIndex].Label, FileGroups[3].Id, sizeIndex));
    yield return FileSizes[sizeIndex].Id;

    // Video length, only for videos with a known duration.
    if (video && (row.VideoDuration ?? row.ItemDuration) is { } duration)
    {
      var lengthIndex = Array.FindIndex(VideoLengths, band => duration < band.Below);
      nodes.Upsert(File, new FacetNodeSpec(FileGroups[4].Id, FileGroups[4].Label, Order: 4, Flags: FacetNodeFlags.OrderedChildren));
      nodes.Upsert(File, new FacetNodeSpec(VideoLengths[lengthIndex].Id, VideoLengths[lengthIndex].Label, FileGroups[4].Id, lengthIndex));
      yield return VideoLengths[lengthIndex].Id;
    }
  }

  /// <summary>The library-wide counts of one pixel size that its note reads.</summary>
  internal sealed class SizeCounts
  {
    public int Items { get; set; }

    public int Bare { get; set; }

    public int Videos { get; set; }

    public Dictionary<string, int> Models { get; } = new(StringComparer.Ordinal);
  }

  /// <summary>
  /// The note of a pixel size from the minnex items of that size in the whole library: a known size
  /// when most have no camera model or are videos; else the camera model that made at least half;
  /// else "iPhone, n models"; else the known size; else "No camera data" when none has a model.
  /// </summary>
  internal static string? SizeNote((int Long, int Short) size, SizeCounts counts)
  {
    var known = KnownSizes.GetValueOrDefault($"{size.Long}x{size.Short}");
    var top = counts.Models
        .OrderByDescending(entry => entry.Value)
        .ThenBy(entry => entry.Key, StringComparer.Ordinal)
        .Select(entry => (Model: entry.Key, Count: entry.Value))
        .FirstOrDefault();
    if (known is not null && (counts.Bare >= counts.Items / 2.0 || counts.Videos >= counts.Items / 2.0))
    {
      return known;
    }

    if (top.Model is not null && top.Count >= counts.Items * 0.5)
    {
      return counts.Models.Count > 1 ? $"{top.Model} and others" : top.Model;
    }

    if (counts.Models.Count > 1 && counts.Models.Keys.All(model => model.StartsWith("iPhone", StringComparison.Ordinal)))
    {
      return string.Create(CultureInfo.InvariantCulture, $"iPhone, {counts.Models.Count} models");
    }

    if (known is not null)
    {
      return known;
    }

    return counts.Bare == counts.Items && counts.Items > 0 ? "No camera data" : null;
  }

  private IReadOnlyDictionary<(int Long, int Short), string?> ReadSizeNotes(SqliteConnection connection, IReadOnlyList<(int Long, int Short)> sizes, CancellationToken cancellationToken)
  {
    if (sizes.Count == 0)
    {
      return new Dictionary<(int, int), string?>();
    }

    var stamp = TryReadSizeCacheStamp(connection);
    List<(int Long, int Short)>? uncachedSizes = null;
    if (stamp is { } currentStamp)
    {
      lock (sizeCacheGate)
      {
        if (cachedSizeCounts is not null && cachedSizeStamp is { } previousStamp)
        {
          if (previousStamp == currentStamp)
          {
            return sizes.ToDictionary(size => size, size => cachedSizeCounts.TryGetValue(size, out var cached) ? SizeNote(size, cached) : null);
          }

          // During an active multi-chunk LibraryFeed build, background WAL writes advance file timestamps between
          // chunks even when existing item visibility and capture profiles have not mutated. Reuse the recent global
          // map within a short window and point-seek only brand-new pixel sizes so 35 chunks do not run 35 full scans.
          if (string.Equals(previousStamp.DataSource, currentStamp.DataSource, StringComparison.OrdinalIgnoreCase)
              && previousStamp.SightStamp == currentStamp.SightStamp
              && previousStamp.MutationGeneration == currentStamp.MutationGeneration
              && DateTimeOffset.UtcNow - cachedSizeAt < ActiveImportSizeCacheWindow)
          {
            uncachedSizes = sizes.Where(size => !cachedSizeCounts.ContainsKey(size)).ToList();
            if (uncachedSizes.Count == 0)
            {
              return sizes.ToDictionary(size => size, size => cachedSizeCounts.TryGetValue(size, out var cached) ? SizeNote(size, cached) : null);
            }
          }
        }
      }
    }

    var counts = new Dictionary<(int Long, int Short), SizeCounts>();
    using var command = connection.CreateCommand();
    const string Select = """
        SELECT max(p.width, p.height), min(p.width, p.height), p.model, p.format_kind, COUNT(*)
        FROM capture_profiles AS p INDEXED BY idx_capture_profiles_pixels
        JOIN minnex_items AS m INDEXED BY idx_minnex_items_shown_revision ON m.shown_revision_id = p.revision_id AND m.state = 'active' AND m.shown_revision_id IS NOT NULL
        WHERE p.width IS NOT NULL AND p.height IS NOT NULL
        """;
    const string GroupBy = " GROUP BY 1, 2, 3, 4;";
    if (uncachedSizes is { Count: <= SizeQueriesPerFill } && stamp is { } incrementalStamp)
    {
      command.CommandText = Select + " AND max(p.width, p.height) = $long AND min(p.width, p.height) = $short GROUP BY p.model, p.format_kind;";
      var longSide = command.Parameters.Add("$long", SqliteType.Integer);
      var shortSide = command.Parameters.Add("$short", SqliteType.Integer);
      foreach (var size in uncachedSizes)
      {
        cancellationToken.ThrowIfCancellationRequested();
        longSide.Value = size.Long;
        shortSide.Value = size.Short;
        Accumulate(command, counts, null);
      }

      lock (sizeCacheGate)
      {
        if (cachedSizeCounts is not null && cachedSizeStamp is { } previous && previous.SightStamp == incrementalStamp.SightStamp && previous.MutationGeneration == incrementalStamp.MutationGeneration)
        {
          foreach (var (size, delta) in counts)
          {
            cachedSizeCounts[size] = delta;
          }

          return sizes.ToDictionary(size => size, size => cachedSizeCounts.TryGetValue(size, out var cached) ? SizeNote(size, cached) : null);
        }
      }
    }

    if (sizes.Count > SizeQueriesPerFill)
    {
      command.Parameters.Clear();
      command.CommandText = Select + GroupBy;
      Accumulate(command, counts, null);
      if (stamp is { } freshStamp)
      {
        lock (sizeCacheGate)
        {
          cachedSizeStamp = freshStamp;
          cachedSizeAt = DateTimeOffset.UtcNow;
          cachedSizeCounts = counts;
        }
      }
    }
    else
    {
      command.CommandText = Select + " AND max(p.width, p.height) = $long AND min(p.width, p.height) = $short GROUP BY p.model, p.format_kind;";
      var longSide = command.Parameters.Add("$long", SqliteType.Integer);
      var shortSide = command.Parameters.Add("$short", SqliteType.Integer);
      foreach (var size in sizes)
      {
        cancellationToken.ThrowIfCancellationRequested();
        longSide.Value = size.Long;
        shortSide.Value = size.Short;
        Accumulate(command, counts, null);
      }
    }

    return sizes.ToDictionary(size => size, size => counts.TryGetValue(size, out var sizeCounts) ? SizeNote(size, sizeCounts) : null);
  }

  private static SizeCacheStamp? TryReadSizeCacheStamp(SqliteConnection connection)
  {
    var dataSource = connection.DataSource;
    if (string.IsNullOrWhiteSpace(dataSource) || string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase))
    {
      return null;
    }

    long sightStamp = 0;
    long maxOrdinal = 0;
    long totalChanges = 0;
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT COALESCE((SELECT n FROM item_sight_stamp WHERE id = 1), 0),
                 COALESCE((SELECT MAX(ordinal) FROM minnex_items), 0),
                 total_changes();
          """;
      using var reader = command.ExecuteReader();
      if (reader.Read())
      {
        sightStamp = reader.GetInt64(0);
        maxOrdinal = reader.GetInt64(1);
        totalChanges = reader.GetInt64(2);
      }
    }

    var dbFile = new FileInfo(dataSource);
    var walFile = new FileInfo(dataSource + "-wal");
    return new SizeCacheStamp(
        dataSource,
        sightStamp,
        maxOrdinal,
        dbFile.Exists ? dbFile.Length : 0,
        dbFile.Exists ? dbFile.LastWriteTimeUtc.Ticks : 0,
        walFile.Exists ? walFile.Length : 0,
        walFile.Exists ? walFile.LastWriteTimeUtc.Ticks : 0,
        Volatile.Read(ref profileMutationGeneration),
        totalChanges);
  }

  private static void Accumulate(SqliteCommand command, Dictionary<(int Long, int Short), SizeCounts> counts, IReadOnlySet<(int Long, int Short)>? wanted)
  {
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var size = (reader.GetInt32(0), reader.GetInt32(1));
      if (wanted is not null && !wanted.Contains(size))
      {
        continue;
      }

      if (!counts.TryGetValue(size, out var sizeCounts))
      {
        sizeCounts = new SizeCounts();
        counts[size] = sizeCounts;
      }

      var count = reader.GetInt32(4);
      sizeCounts.Items += count;
      if (string.Equals(reader.GetString(3), CaptureProfiles.VideoKind, StringComparison.Ordinal))
      {
        sizeCounts.Videos += count;
      }

      if (reader.IsDBNull(2))
      {
        sizeCounts.Bare += count;
      }
      else
      {
        var model = reader.GetString(2);
        sizeCounts.Models[model] = sizeCounts.Models.GetValueOrDefault(model) + count;
      }
    }
  }

  // ---------------------------------------------------------------- rows

  private static Dictionary<string, CaptureFacetRow> ReadRows(SqliteConnection connection, IEnumerable<string> minnexItemIds)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT m.id, m.aspect_ratio, m.duration_seconds, c.file_format, c.size, COALESCE(fi.quarter_turns, 0),
               p.revision_id IS NOT NULL, p.format, p.format_kind, p.width, p.height, p.side, p.lens_class, p.lens_name, p.zoom_step,
               p.modes, p.origin_kind, p.origin_app, p.source_key, p.source_kind, p.duration_seconds,
               EXISTS (SELECT 1 FROM file_copies AS clip WHERE clip.minnex_item_id = m.id AND clip.capture_role = 'motion_clip'),
               m.camera_make, m.camera_model, m.lens_model,
               COALESCE(p.camera_data, 0),
               si.minnex_item_id IS NOT NULL,
               sr.minnex_item_id IS NOT NULL
        FROM minnex_items AS m
        JOIN file_copies AS c ON c.id = m.canonical_file_copy_id
        LEFT JOIN file_copy_intent AS fi ON fi.file_copy_id = c.id
        LEFT JOIN capture_profiles AS p ON p.revision_id = m.shown_revision_id
        LEFT JOIN item_scan_intent AS si ON si.minnex_item_id = m.id
        LEFT JOIN item_scan_rejections AS sr ON sr.minnex_item_id = m.id
        WHERE m.id IN (SELECT value FROM json_each($ids));
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    var rows = new Dictionary<string, CaptureFacetRow>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      string? Text(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
      var side = Text(11);
      var cameraMake = Text(22);
      var cameraModel = Text(23);
      var lensModel = Text(24);
      var cameraData = reader.GetInt64(25) == 1 || cameraMake is not null || cameraModel is not null || lensModel is not null;
      var scanMarked = reader.GetInt64(26) == 1;
      var scanRejected = reader.GetInt64(27) == 1;
      var originKind = Text(16);
      var originApp = Text(17);
      var sourceKey = Text(18);
      var sourceKind = Text(19);
      if (scanMarked)
      {
        originApp = originKind == CaptureOrigins.Scan ? originApp : null;
        originKind = CaptureOrigins.Scan;
        sourceKind = "scan";
        if (string.IsNullOrWhiteSpace(sourceKey) || string.Equals(sourceKey, "No camera data", StringComparison.Ordinal))
        {
          sourceKey = CaptureProfiles.SourceKeyOf(cameraMake, cameraModel, CaptureOrigins.Scan, originApp);
        }
      }
      else if (scanRejected)
      {
        if (originKind == CaptureOrigins.Scan)
        {
          originKind = cameraData ? CaptureOrigins.Camera : CaptureOrigins.None;
          originApp = null;
        }

        if (sourceKind == "scan")
        {
          if (string.Equals(sourceKey, "Scans", StringComparison.Ordinal))
          {
            sourceKey = CaptureProfiles.SourceKeyOf(cameraMake, cameraModel, originKind ?? CaptureOrigins.None, originApp);
          }

          sourceKind = CaptureProfiles.SourceKindWithoutScan(cameraMake, cameraModel, sourceKey ?? string.Empty);
        }
      }

      var (lensClass, lensName) = CaptureProfiles.LensOf(
          cameraModel,
          CaptureProfiles.ModelWithoutMake(cameraMake, cameraModel),
          lensModel,
          side);
      rows[reader.GetString(0)] = new CaptureFacetRow(
          reader.IsDBNull(1) ? null : reader.GetDouble(1),
          reader.IsDBNull(2) ? null : reader.GetDouble(2),
          reader.GetString(3),
          reader.GetInt64(4),
          reader.GetInt32(5),
          reader.GetInt64(6) == 1,
          Text(7),
          Text(8),
          reader.IsDBNull(9) ? null : reader.GetInt32(9),
          reader.IsDBNull(10) ? null : reader.GetInt32(10),
          side,
          lensClass,
          lensName,
          reader.IsDBNull(14) ? null : reader.GetDouble(14),
          reader.IsDBNull(15) ? 0 : reader.GetInt64(15),
          originKind,
          originApp,
          sourceKey,
          sourceKind,
          reader.IsDBNull(20) ? null : reader.GetDouble(20),
          reader.GetInt64(21) == 1);
    }

    return rows;
  }

  /// <summary>What the capture dimensions read of one minnex item.</summary>
  private sealed record CaptureFacetRow(
      double? AspectRatio,
      double? ItemDuration,
      string FileFormat,
      long FileSize,
      int QuarterTurns,
      bool Classified,
      string? Format,
      string? FormatKind,
      int? Width,
      int? Height,
      string? Side,
      string? LensClass,
      string? LensName,
      double? ZoomStep,
      long Modes,
      string? OriginKind,
      string? OriginApp,
      string? SourceKey,
      string? SourceKind,
      double? VideoDuration,
      bool Live)
  {
    public (int Long, int Short)? PixelSize => Width is { } width && Height is { } height ? (Math.Max(width, height), Math.Min(width, height)) : null;
  }

  /// <summary>Upserts each node once per fill.</summary>
  private sealed class NodeSet
  {
    private readonly FacetIndexBatch batch;
    private readonly HashSet<(string Dimension, string Id)> added = new();

    public NodeSet(FacetIndexBatch batch)
    {
      this.batch = batch;
    }

    public void Upsert(string dimension, FacetNodeSpec node)
    {
      if (added.Add((dimension, node.Id)))
      {
        batch.UpsertNode(dimension, node);
      }
    }
  }
}
