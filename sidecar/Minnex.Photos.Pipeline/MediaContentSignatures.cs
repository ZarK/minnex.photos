using System.Buffers.Binary;

namespace Minnex.Photos.Pipeline;

/// <summary>Whether the first bytes of a file hold the signature of one media type.</summary>
public delegate bool MediaContentMatcher(ReadOnlySpan<byte> head);

/// <summary>The byte signature of one media type, and the file format a file of that type is stored with.</summary>
public sealed record MediaContentSignature(string Id, string FileFormat, MediaContentMatcher Matches);

/// <summary>
/// The signatures a file of one extension may start with. <see cref="Required"/>: every valid file of the extension starts
/// with one of them, so a file that starts with none holds no photo or video.
/// </summary>
public sealed record MediaExtensionContent(IReadOnlyList<string> SignatureIds, bool Required);

/// <summary>What the first bytes of a file say about the type its name gives.</summary>
public enum MediaContentMatch
{
  /// <summary>The bytes hold a signature of the type of the name.</summary>
  Agrees,

  /// <summary>The bytes hold the signature of another media type.</summary>
  OtherMedia,

  /// <summary>The type of the name needs a signature, and the bytes hold none: the file holds no photo or video.</summary>
  NotMedia,

  /// <summary>The bytes hold no signature, and the type of the name needs none: the name decides.</summary>
  NoSignature,
}

/// <param name="FileFormat">The file format of the type the bytes hold; set for <see cref="MediaContentMatch.OtherMedia"/> only.</param>
public readonly record struct MediaContentVerdict(MediaContentMatch Match, string? FileFormat);

/// <summary>The byte signatures of the media types of the catalog, and the signatures each extension agrees with.</summary>
public static class MediaContentSignatures
{
  /// <summary>How many bytes from the start of a file the signatures read.</summary>
  public const int HeadLength = 1024;

  private static readonly string[] AvifBrands = { "avif", "avis" };
  private static readonly string[] HeicBrands = { "heic", "heix", "hevc", "hevx", "heim", "heis", "hevm", "hevs" };
  private static readonly string[] HeifBrands = { "mif1", "mif2", "mif3", "msf1", "heif" };
  private static readonly string[] QuickTimeAtoms = { "moov", "wide", "free", "skip", "pnot" };
  private static readonly uint[] BitmapHeaderSizes = { 12, 40, 52, 56, 64, 108, 124 };
  private static readonly (int Offset, int Period)[] TransportStreamPackets = { (0, 188), (4, 192), (0, 204) };

  /// <summary>Every signature, in the order they are tried: the first that matches decides.</summary>
  public static IReadOnlyList<MediaContentSignature> All { get; } = new MediaContentSignature[]
  {
    new("jpeg", "jpg", head => StartsWith(head, 0xFF, 0xD8, 0xFF)),
    new("png", "png", head => StartsWith(head, 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A)),
    new("gif", "gif", head => StartsWith(head, "GIF87a"u8) || StartsWith(head, "GIF89a"u8)),
    new("riff_webp", "webp", head => Riff(head, "WEBP"u8)),
    new("riff_avi", "avi", head => Riff(head, "AVI "u8)),
    new("riff_cdxa", "mpg", head => Riff(head, "CDXA"u8)),
    new("psd", "psd", head => StartsWith(head, "8BPS"u8) && At(head, 4, 0x00, 0x01)),
    new("psb", "psb", head => StartsWith(head, "8BPS"u8) && At(head, 4, 0x00, 0x02)),
    new("raf", "raf", head => StartsWith(head, "FUJIFILMCCD-RAW"u8)),
    new("orf", "orf", head => StartsWith(head, "IIRO"u8) || StartsWith(head, "IIRS"u8) || StartsWith(head, "MMOR"u8)),
    new("panasonic_raw", "rw2", head => StartsWith(head, 0x49, 0x49, 0x55, 0x00)),
    new("crw", "crw", head => StartsWith(head, 0x49, 0x49, 0x1A, 0x00, 0x00, 0x00) && At(head, 6, "HEAPCCDR"u8)),
    new("mrw", "mrw", head => StartsWith(head, 0x00) && At(head, 1, "MRM"u8)),
    new("x3f", "x3f", head => StartsWith(head, "FOVb"u8)),
    new("ari", "ari", head => StartsWith(head, "ARRI"u8) && (At(head, 4, 0x12, 0x34, 0x56, 0x78) || At(head, 4, 0x78, 0x56, 0x34, 0x12))),
    new("dcm", "dcm", head => At(head, 128, "DICM"u8)),
    new("cr2", "cr2", head => StartsWith(head, 0x49, 0x49, 0x2A, 0x00) && At(head, 8, 0x43, 0x52, 0x02)),
    new("tiff", "tif", head => StartsWith(head, 0x49, 0x49, 0x2A, 0x00) || StartsWith(head, 0x4D, 0x4D, 0x00, 0x2A)
        || StartsWith(head, 0x49, 0x49, 0x2B, 0x00) || StartsWith(head, 0x4D, 0x4D, 0x00, 0x2B)),
    new("exr", "exr", head => StartsWith(head, 0x76, 0x2F, 0x31, 0x01)),
    new("qoi", "qoi", head => StartsWith(head, "qoif"u8)),
    new("dpx", "dpx", head => StartsWith(head, "SDPX"u8) || StartsWith(head, "XPDS"u8)),
    new("cin", "cin", head => StartsWith(head, 0x80, 0x2A, 0x5F, 0xD7)),
    new("farbfeld", "farbfeld", head => StartsWith(head, "farbfeld"u8)),
    new("bmp", "bmp", IsBitmap),
    new("cr3", "cr3", head => FileTypeBox.Of(head) is { } box && box.MajorIs(head, "crx "u8)),
    new("avif", "avif", head => FileTypeBox.Of(head) is { } box && box.HoldsAny(head, AvifBrands)),
    new("heic", "heic", head => FileTypeBox.Of(head) is { } box && box.HoldsAny(head, HeicBrands)),
    new("heif", "heif", head => FileTypeBox.Of(head) is { } box && box.HoldsAny(head, HeifBrands)),
    new("mov", "mov", IsQuickTime),
    new("mp4", "mp4", head => FileTypeBox.Of(head) is not null),
    new("ebml", "mkv", head => StartsWith(head, 0x1A, 0x45, 0xDF, 0xA3)),
    new("asf", "wmv", head => StartsWith(head, 0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11)),
    new("wtv", "wtv", head => StartsWith(head, 0xB7, 0xD8, 0x00, 0x20, 0x37, 0x49, 0xDA, 0x11, 0xA6, 0x4E, 0x00, 0x07, 0xE9, 0x5E, 0xAD, 0x8D)),
    new("flv", "flv", head => StartsWith(head, "FLV"u8) && At(head, 3, 0x01)),
    new("ogg", "ogv", head => StartsWith(head, "OggS"u8)),
    new("rm", "rm", head => StartsWith(head, ".RMF"u8)),
    new("mxf", "mxf", head => StartsWith(head, 0x06, 0x0E, 0x2B, 0x34)),
    new("mpeg_ps", "mpg", head => StartsWith(head, 0x00, 0x00, 0x01, 0xBA) || StartsWith(head, 0x00, 0x00, 0x01, 0xB3)),
    new("mpeg_ts", "ts", IsTransportStream),
    new("jxl", "jxl", head => StartsWith(head, 0xFF, 0x0A) || StartsWith(head, 0x00, 0x00, 0x00, 0x0C, 0x4A, 0x58, 0x4C, 0x20, 0x0D, 0x0A, 0x87, 0x0A)),
    new("jp2", "jp2", head => StartsWith(head, 0x00, 0x00, 0x00, 0x0C, 0x6A, 0x50, 0x20, 0x20, 0x0D, 0x0A, 0x87, 0x0A)),
    new("j2c", "jpc", head => StartsWith(head, 0xFF, 0x4F, 0xFF, 0x51)),
    new("nar", "nar", IsNarArchive),
    new("ora", "ora", IsOraArchive),
    new("eip", "eip", IsEipArchive),
  };

  /// <summary>The signatures each extension agrees with; key: the extension without its dot, in lower case.</summary>
  public static IReadOnlyDictionary<string, MediaExtensionContent> ByExtension { get; } = BuildByExtension();

  /// <summary>The discoverable extensions that have no signature: the name decides, unless the bytes hold another type.</summary>
  public static IReadOnlySet<string> NoSignatureExtensions { get; } = new HashSet<string>(
      Words("""
          avs cur dcx dds dib fits fpx hdr icn icns ico jbig jng miff pam pbm pcd pct pcx pfm pgm pict pnm ppm rle sgi tga tim
          viff wbmp wpg xbm xpm xwd ani mng cgm emf eps ps svg wmf abr acdc afphoto cnv cpt cvx gsd jbr kra pbr psp xcf
          pspimage dv dif mdc
          """),
      StringComparer.Ordinal);

  /// <summary>The first signature whose bytes the head holds, or null.</summary>
  public static MediaContentSignature? Match(ReadOnlySpan<byte> head)
  {
    foreach (var signature in All)
    {
      if (signature.Matches(head))
      {
        return signature;
      }
    }

    return null;
  }

  private static Dictionary<string, MediaExtensionContent> BuildByExtension()
  {
    var table = new (string Extensions, string[] SignatureIds, bool Required)[]
    {
      ("jpg jpeg jpe jfif mpo jps", new[] { "jpeg" }, true),
      ("nar", new[] { "nar" }, true),
      ("ora", new[] { "ora" }, true),
      ("eip", new[] { "eip" }, true),
      ("png apng", new[] { "png" }, true),
      ("gif", new[] { "gif" }, true),
      ("webp", new[] { "riff_webp" }, true),
      ("bmp", new[] { "bmp" }, true),
      ("tif tiff", new[] { "tiff" }, true),
      ("exr", new[] { "exr" }, true),
      ("qoi", new[] { "qoi" }, true),
      ("dpx", new[] { "dpx" }, true),
      ("cin", new[] { "cin" }, true),
      ("dcm", new[] { "dcm" }, false),
      ("farbfeld ff", new[] { "farbfeld" }, true),
      ("avif", new[] { "avif" }, true),
      ("heic hif", new[] { "heic", "heif" }, true),
      ("heif", new[] { "heic", "heif", "avif" }, true),
      ("jxl", new[] { "jxl" }, true),
      ("jp2 j2k jpc j2c", new[] { "jp2", "j2c" }, true),
      ("psd", new[] { "psd" }, true),
      ("psb", new[] { "psb" }, true),
      ("mov qt mp4 m4v ismv 3gp 3g2 f4v f4p lrv mp4v lrf insv 360", new[] { "mov", "mp4" }, true),
      ("mkv webm", new[] { "ebml" }, true),
      ("avi", new[] { "riff_avi" }, true),
      ("wmv asf dvr-ms", new[] { "asf" }, true),
      ("wtv", new[] { "wtv" }, true),
      ("flv", new[] { "flv" }, true),
      ("ogv ogm", new[] { "ogg" }, true),
      ("rm rmvb", new[] { "rm" }, true),
      ("mod dat", new[] { "mpeg_ps", "riff_cdxa" }, true),
      ("mpg vob mpeg", new[] { "mpeg_ps", "riff_cdxa" }, false),
      ("ts mts m2ts m2t tod", new[] { "mpeg_ts" }, false),
      ("mxf", new[] { "mxf" }, false),
      ("dng 3fr arw craw sraw cs1 dcr erf fff gpr mos nef pef srw mef arq iiq srf sr2 kdc nrw sti", new[] { "tiff" }, false),
      ("cr2", new[] { "cr2", "tiff" }, false),
      ("orf ori", new[] { "orf" }, false),
      ("rw2", new[] { "panasonic_raw" }, false),
      ("rwl raw", new[] { "panasonic_raw", "tiff" }, false),
      ("raf", new[] { "raf" }, false),
      ("crw", new[] { "crw" }, false),
      ("mrw", new[] { "mrw" }, false),
      ("x3f", new[] { "x3f" }, false),
      ("ari", new[] { "ari" }, true),
      ("cr3 crm", new[] { "cr3" }, false),
    };
    var byExtension = new Dictionary<string, MediaExtensionContent>(StringComparer.Ordinal);
    foreach (var (extensions, signatureIds, required) in table)
    {
      var content = new MediaExtensionContent(signatureIds, required);
      foreach (var extension in Words(extensions))
      {
        byExtension.Add(extension, content);
      }
    }

    return byExtension;
  }

  private static string[] Words(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

  private static bool StartsWith(ReadOnlySpan<byte> head, params ReadOnlySpan<byte> bytes) => At(head, 0, bytes);

  private static bool At(ReadOnlySpan<byte> head, int offset, params ReadOnlySpan<byte> bytes) =>
      head.Length >= offset + bytes.Length && head.Slice(offset, bytes.Length).SequenceEqual(bytes);

  /// <summary>Whether four bytes of the head at <paramref name="offset"/> are one of the four-letter codes.</summary>
  private static bool CodeAt(ReadOnlySpan<byte> head, int offset, string[] codes)
  {
    if (head.Length < offset + 4)
    {
      return false;
    }

    var code = head.Slice(offset, 4);
    foreach (var candidate in codes)
    {
      if (code[0] == candidate[0] && code[1] == candidate[1] && code[2] == candidate[2] && code[3] == candidate[3])
      {
        return true;
      }
    }

    return false;
  }

  private static bool Riff(ReadOnlySpan<byte> head, ReadOnlySpan<byte> form) => StartsWith(head, "RIFF"u8) && At(head, 8, form);

  private static bool IsBitmap(ReadOnlySpan<byte> head) =>
      head.Length >= 18
      && StartsWith(head, "BM"u8)
      && At(head, 6, 0x00, 0x00, 0x00, 0x00)
      && BitmapHeaderSizes.Contains(BinaryPrimitives.ReadUInt32LittleEndian(head.Slice(14, 4)));

  private static bool IsQuickTime(ReadOnlySpan<byte> head)
  {
    if (FileTypeBox.Of(head) is { } box)
    {
      return box.MajorIs(head, "qt  "u8);
    }

    return At(head, 4, "mdat"u8) || (head.Length >= 8 && head[0] == 0x00 && CodeAt(head, 4, QuickTimeAtoms));
  }

  /// <summary>
  /// A Nokia Lumia Living Image / Rich Capture <c>.nar</c> ZIP archive starts with a ZIP local file header whose first entry
  /// is a still frame (<c>.jpg</c>/<c>.jpeg</c>), motion clip (<c>.mp4</c>), or Lumia XML manifest (<c>context.xml</c>,
  /// <c>content.xml</c>, <c>richsettings.xml</c>), keeping generic ZIP-based documents (<c>.kra</c>, <c>.ora</c>, <c>.docx</c>)
  /// from matching as <c>.nar</c>.
  /// </summary>
  private static bool IsNarArchive(ReadOnlySpan<byte> head)
  {
    if (head.Length < 34 || !StartsWith(head, 0x50, 0x4B, 0x03, 0x04))
    {
      return false;
    }

    var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(head.Slice(26, 2));
    if (nameLength is < 5 or > 256 || head.Length < 30 + nameLength)
    {
      return false;
    }

    var entryName = System.Text.Encoding.ASCII.GetString(head.Slice(30, nameLength));
    var leaf = entryName;
    var slash = Math.Max(leaf.LastIndexOf('/'), leaf.LastIndexOf('\\'));
    if (slash >= 0)
    {
      leaf = leaf[(slash + 1)..];
    }

    return leaf.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
        || leaf.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
        || leaf.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)
        || string.Equals(leaf, "context.xml", StringComparison.OrdinalIgnoreCase)
        || string.Equals(leaf, "content.xml", StringComparison.OrdinalIgnoreCase)
        || string.Equals(leaf, "richsettings.xml", StringComparison.OrdinalIgnoreCase);
  }

  /// <summary>
  /// An OpenRaster (<c>.ora</c>) ZIP archive starts with an uncompressed <c>mimetype</c> entry
  /// holding <c>image/openraster</c>, distinguishing it cleanly from Krita (<c>.kra</c>) and generic ZIP files.
  /// </summary>
  private static bool IsOraArchive(ReadOnlySpan<byte> head)
  {
    if (head.Length < 54 || !StartsWith(head, 0x50, 0x4B, 0x03, 0x04))
    {
      return false;
    }

    var compressionMethod = BinaryPrimitives.ReadUInt16LittleEndian(head.Slice(8, 2));
    var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(head.Slice(26, 2));
    var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(head.Slice(28, 2));
    if (compressionMethod != 0 || nameLength != 8)
    {
      return false;
    }

    var payloadOffset = 30 + nameLength + extraLength;
    return At(head, 30, "mimetype"u8)
        && payloadOffset + 16 <= head.Length
        && At(head, payloadOffset, "image/openraster"u8);
  }

  private static readonly string[] EipFirstEntryExtensions =
  {
    ".iiq", ".dng", ".cr2", ".cr3", ".crw", ".nef", ".nrw", ".arw", ".srf", ".sr2",
    ".raf", ".orf", ".ori", ".rw2", ".rwl", ".pef", ".dcr", ".kdc", ".3fr", ".fff",
    ".mos", ".mef", ".erf", ".srw", ".x3f", ".mdc", ".sti", ".raw", ".ari",
    ".cos", ".lcc",
  };

  /// <summary>
  /// A Capture One Enhanced Image Package (<c>.eip</c>) ZIP archive starts with a ZIP local file
  /// header whose first entry is a camera RAW file or Capture One settings file (<c>.cos</c>/<c>.lcc</c>).
  /// </summary>
  private static bool IsEipArchive(ReadOnlySpan<byte> head)
  {
    if (head.Length < 34 || !StartsWith(head, 0x50, 0x4B, 0x03, 0x04))
    {
      return false;
    }

    var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(head.Slice(26, 2));
    if (nameLength is < 5 or > 256 || head.Length < 30 + nameLength)
    {
      return false;
    }

    var entryName = System.Text.Encoding.ASCII.GetString(head.Slice(30, nameLength));
    var leaf = entryName;
    var slash = Math.Max(leaf.LastIndexOf('/'), leaf.LastIndexOf('\\'));
    if (slash >= 0)
    {
      leaf = leaf[(slash + 1)..];
    }

    foreach (var ext in EipFirstEntryExtensions)
    {
      if (leaf.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
      {
        return true;
      }
    }

    return false;
  }

  /// <summary>
  /// Transport stream packets of 188, 192 or 204 bytes: the sync byte <c>47</c> at every packet start inside the head, and
  /// at least three packet starts.
  /// </summary>
  private static bool IsTransportStream(ReadOnlySpan<byte> head)
  {
    foreach (var (offset, period) in TransportStreamPackets)
    {
      var packets = 0;
      var syncs = true;
      for (var at = offset; at < head.Length; at += period)
      {
        if (head[at] != 0x47)
        {
          syncs = false;
          break;
        }

        packets++;
      }

      if (syncs && packets >= 3)
      {
        return true;
      }
    }

    return false;
  }

  /// <summary>
  /// An ISO base media file type box at the start of the head: the head holds at least 12 bytes, byte 0 is zero and bytes
  /// 4 to 7 are <c>ftyp</c>. Its brands are the major brand (bytes 8 to 11), the four bytes at 12 to 15, and every four
  /// bytes from 16 to the end of the box or of the head, whichever comes first.
  /// </summary>
  private readonly record struct FileTypeBox(int BrandsEnd)
  {
    public static FileTypeBox? Of(ReadOnlySpan<byte> head)
    {
      if (head.Length < 12 || head[0] != 0x00 || !At(head, 4, "ftyp"u8))
      {
        return null;
      }

      var boxLength = BinaryPrimitives.ReadUInt32BigEndian(head[..4]);
      return new FileTypeBox((int)Math.Min(boxLength, (uint)head.Length));
    }

    public bool MajorIs(ReadOnlySpan<byte> head, ReadOnlySpan<byte> brand) => At(head, 8, brand);

    public bool HoldsAny(ReadOnlySpan<byte> head, params string[] brands)
    {
      if (CodeAt(head, 8, brands) || CodeAt(head, 12, brands))
      {
        return true;
      }

      for (var at = 16; at + 4 <= BrandsEnd; at += 4)
      {
        if (CodeAt(head, at, brands))
        {
          return true;
        }
      }

      return false;
    }
  }
}
