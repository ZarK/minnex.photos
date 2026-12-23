using System.Globalization;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The tags an export writes into a file from the merged metadata of its minnex item: each value in the tags import reads
/// it from, and each value the minnex item does not have removed, so the file agrees with the merged metadata. Image files
/// and video files hold their values in tags of their own. The XMP sidecar written beside every file holds the same
/// values in XMP tags only (<see cref="ForSidecar"/>).
/// </summary>
internal static class ExportMetadataTags
{
  private const string Title = "title";
  private const string Description = "description";
  private const string Keywords = "keywords";
  private const string Date = "date";
  private const string Position = "position";
  private const string Altitude = "altitude";
  private const string Place = "place";
  private const string Camera = "camera";
  private const string Lens = "lens";
  private const string Aperture = "aperture";
  private const string ExposureTime = "exposure_time";
  private const string Iso = "iso";
  private const string FocalLength = "focal_length";
  private const string Flash = "flash";
  private const string People = "people";

  /// <summary>The IPTC character set: written with the IPTC text values, so text outside the Latin letters reads back as written.</summary>
  private const string IptcCharacterSet = "IPTC:CodedCharacterSet";

  private static readonly string[] ImagePositionTags = ["GPS:All", "XMP-exif:GPSLatitude", "XMP-exif:GPSLongitude", "XMP-exif:GPSAltitude", "XMP-exif:GPSAltitudeRef"];
  private static readonly string[] ImageAltitudeTags = ["EXIF:GPSAltitude", "EXIF:GPSAltitudeRef", "XMP-exif:GPSAltitude", "XMP-exif:GPSAltitudeRef"];

  /// <summary>Every tag name <see cref="ForFile"/> can set or remove, with the group of the value it holds.</summary>
  public static IReadOnlyDictionary<string, string> TagGroups { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
  {
    ["XMP-dc:Title"] = Title,
    ["IPTC:ObjectName"] = Title,
    // Set with any IPTC text value; it is the encoding of those values, so it belongs to the first of them.
    [IptcCharacterSet] = Title,
    ["XMP-dc:Description"] = Description,
    ["IPTC:Caption-Abstract"] = Description,
    ["XMP-dc:Subject"] = Keywords,
    ["IPTC:Keywords"] = Keywords,
    ["EXIF:DateTimeOriginal"] = Date,
    ["EXIF:SubSecTimeOriginal"] = Date,
    ["EXIF:OffsetTimeOriginal"] = Date,
    ["XMP-photoshop:DateCreated"] = Date,
    ["Keys:CreationDate"] = Date,
    ["EXIF:Make"] = Camera,
    ["EXIF:Model"] = Camera,
    ["Keys:Make"] = Camera,
    ["Keys:Model"] = Camera,
    ["EXIF:LensModel"] = Lens,
    ["XMP-exifEX:LensModel"] = Lens,
    ["EXIF:FNumber"] = Aperture,
    ["XMP-exif:FNumber"] = Aperture,
    ["EXIF:ExposureTime"] = ExposureTime,
    ["XMP-exif:ExposureTime"] = ExposureTime,
    ["EXIF:ISO"] = Iso,
    ["XMP-exif:ISO"] = Iso,
    ["EXIF:FocalLength"] = FocalLength,
    ["XMP-exif:FocalLength"] = FocalLength,
    ["XMP-exif:FlashFired"] = Flash,
    ["GPS:All"] = Position,
    ["EXIF:GPSLatitude"] = Position,
    ["EXIF:GPSLatitudeRef"] = Position,
    ["EXIF:GPSLongitude"] = Position,
    ["EXIF:GPSLongitudeRef"] = Position,
    ["XMP-exif:GPSLatitude"] = Position,
    ["XMP-exif:GPSLongitude"] = Position,
    ["Keys:GPSCoordinates"] = Position,
    ["UserData:GPSCoordinates"] = Position,
    ["ItemList:GPSCoordinates"] = Position,
    ["EXIF:GPSAltitude"] = Altitude,
    ["EXIF:GPSAltitudeRef"] = Altitude,
    ["XMP-exif:GPSAltitude"] = Altitude,
    ["XMP-exif:GPSAltitudeRef"] = Altitude,
    ["XMP-photoshop:Country"] = Place,
    ["IPTC:Country-PrimaryLocationName"] = Place,
    ["XMP-iptcCore:CountryCode"] = Place,
    ["IPTC:Country-PrimaryLocationCode"] = Place,
    ["XMP-photoshop:State"] = Place,
    ["IPTC:Province-State"] = Place,
    ["XMP-photoshop:City"] = Place,
    ["IPTC:City"] = Place,
    ["XMP-iptcCore:Location"] = Place,
    ["IPTC:Sub-location"] = Place,
    ["XMP-iptcExt:LocationCreated"] = Place,
    ["XMP-mwg-rs:RegionInfo"] = People,
    ["XMP-iptcExt:PersonInImage"] = People,
    ["XMP-MP:RegionInfoMP"] = People,
  };

  /// <summary>The group of the albums of a minnex item written once, which only its sidecar holds.</summary>
  private const string Albums = "albums";

  /// <summary>The tag of the albums of a sidecar: one collection per album, with its name and its place among the album folders.</summary>
  public const string CollectionsTag = "XMP-mwg-coll:Collections";

  /// <summary>The start of the collection URI of an album of Minnex Photos; the folder names and the album name follow it.</summary>
  public const string AlbumUriPrefix = "minnex-photos:album/";

  /// <summary>Every tag name <see cref="ForSidecar"/> can set, with the group of the value it holds.</summary>
  public static IReadOnlyDictionary<string, string> SidecarTagGroups { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
  {
    ["XMP-dc:Title"] = Title,
    ["XMP-dc:Description"] = Description,
    ["XMP-dc:Subject"] = Keywords,
    ["XMP-photoshop:DateCreated"] = Date,
    ["XMP-exif:GPSLatitude"] = Position,
    ["XMP-exif:GPSLongitude"] = Position,
    ["XMP-exif:GPSAltitude"] = Altitude,
    ["XMP-exif:GPSAltitudeRef"] = Altitude,
    ["XMP-photoshop:Country"] = Place,
    ["XMP-iptcCore:CountryCode"] = Place,
    ["XMP-photoshop:State"] = Place,
    ["XMP-photoshop:City"] = Place,
    ["XMP-iptcCore:Location"] = Place,
    ["XMP-iptcExt:LocationCreated"] = Place,
    ["XMP-tiff:Make"] = Camera,
    ["XMP-tiff:Model"] = Camera,
    ["XMP-exifEX:LensModel"] = Lens,
    ["XMP-exif:FNumber"] = Aperture,
    ["XMP-exif:ExposureTime"] = ExposureTime,
    ["XMP-exif:ISO"] = Iso,
    ["XMP-exif:FocalLength"] = FocalLength,
    ["XMP-exif:FlashFired"] = Flash,
    ["XMP-mwg-rs:RegionInfo"] = People,
    ["XMP-iptcExt:PersonInImage"] = People,
    [CollectionsTag] = Albums,
  };

  /// <summary>
  /// The tags of the sidecar of any file of the minnex item, image, RAW or video: every value of the record in the XMP
  /// tags import reads from a sidecar, the people and pet regions/names of this file, and the albums of a minnex item
  /// written once. The sidecar is a new file, so a value the record does not have is left out and no tag is removed.
  /// </summary>
  public static JsonObject ForSidecar(
      ExportItemMetadata item,
      IReadOnlyList<ExportAlbumName> albums,
      ExportFilePeople? people = null,
      bool aiValues = true)
  {
    var tags = new TagSet();
    tags.Text(item.Title, "XMP-dc:Title");
    tags.Text(item.Description, "XMP-dc:Description");
    tags.List(KeywordsOf(item, aiValues), "XMP-dc:Subject");
    if (CaptureTime(item) is { } local)
    {
      tags.Put("XMP-photoshop:DateCreated", XmpDate(local, item));
    }

    if (item.Position is { } position)
    {
      tags.Put("XMP-exif:GPSLatitude", position.Latitude);
      tags.Put("XMP-exif:GPSLongitude", position.Longitude);
      if (position.Altitude is { } altitude)
      {
        tags.Put("XMP-exif:GPSAltitude", Math.Abs(altitude));
        tags.Put("XMP-exif:GPSAltitudeRef", altitude < 0 ? "Below Sea Level" : "Above Sea Level");
      }
    }

    XmpPlaceTags(item.Place, tags);
    tags.Text(item.CameraMake, "XMP-tiff:Make");
    tags.Text(item.CameraModel, "XMP-tiff:Model");
    tags.Text(item.LensModel, "XMP-exifEX:LensModel");
    tags.Number(item.Aperture, "XMP-exif:FNumber");
    tags.Number(item.ExposureTime, "XMP-exif:ExposureTime");
    tags.Number(item.Iso, "XMP-exif:ISO");
    tags.Number(item.FocalLength, "XMP-exif:FocalLength");
    tags.Text(FlashText(item.FlashFired), "XMP-exif:FlashFired");
    if (people?.Regions is { Count: > 0 } regions)
    {
      tags.Put("XMP-mwg-rs:RegionInfo", RegionInfo(regions));
    }

    tags.List(people?.Names ?? [], "XMP-iptcExt:PersonInImage");
    if (albums.Count > 0)
    {
      tags.Put(CollectionsTag, new JsonArray(albums.Select(album => (JsonNode?)new JsonObject
      {
        ["CollectionName"] = album.Name,
        ["CollectionURI"] = AlbumUri(album),
      }).ToArray()));
    }

    return tags.Set;
  }

  /// <summary>
  /// The collection URI of an album: <see cref="AlbumUriPrefix"/>, then the folder names and the album name, each escaped
  /// as a URI data string and joined with <c>/</c>. Album <c>Rome</c> in <c>Travel</c> / <c>2019</c> gives
  /// <c>minnex-photos:album/Travel/2019/Rome</c>.
  /// </summary>
  public static string AlbumUri(ExportAlbumName album) =>
      AlbumUriPrefix + string.Join('/', album.Folders.Append(album.Name).Select(Uri.EscapeDataString));

  /// <summary>The tags of one file of the minnex item: an image file, or a video file when <paramref name="video"/>.</summary>
  public static ExportTagSet ForFile(
      ExportItemMetadata item,
      bool video,
      ExportFilePeople? people = null,
      bool aiValues = true)
  {
    var tags = new TagSet();
    if (video)
    {
      VideoTags(item, people ?? ExportFilePeople.Empty, aiValues, tags);
    }
    else
    {
      ImageTags(item, people ?? ExportFilePeople.Empty, aiValues, tags);
    }

    var recodeIptc = tags.Set.Any(tag => tag.Key.StartsWith("IPTC:", StringComparison.Ordinal));
    if (recodeIptc)
    {
      tags.Set[IptcCharacterSet] = "UTF8";
    }

    return new ExportTagSet(tags.Set, tags.Remove, recodeIptc);
  }

  private static void ImageTags(ExportItemMetadata item, ExportFilePeople people, bool aiValues, TagSet tags)
  {
    tags.Text(item.Title, "XMP-dc:Title", "IPTC:ObjectName");
    tags.Text(item.Description, "XMP-dc:Description", "IPTC:Caption-Abstract");
    tags.List(KeywordsOf(item, aiValues), "XMP-dc:Subject", "IPTC:Keywords");
    if (CaptureTime(item) is { } local)
    {
      tags.Put("EXIF:DateTimeOriginal", Exif(local));
      tags.Text(item.Subsecond, "EXIF:SubSecTimeOriginal");
      tags.Text(item.OffsetMinutes is { } offset ? Offset(offset) : null, "EXIF:OffsetTimeOriginal");
      tags.Put("XMP-photoshop:DateCreated", XmpDate(local, item));
    }

    tags.Text(item.CameraMake, "EXIF:Make");
    tags.Text(item.CameraModel, "EXIF:Model");
    tags.Text(item.LensModel, "EXIF:LensModel");
    tags.Number(item.Aperture, "EXIF:FNumber");
    tags.Number(item.ExposureTime, "EXIF:ExposureTime");
    tags.Number(item.Iso, "EXIF:ISO");
    tags.Number(item.FocalLength, "EXIF:FocalLength");
    tags.Text(FlashText(item.FlashFired), "XMP-exif:FlashFired");
    ImagePlaceTags(item.Place, tags);
    FilePeopleTags(people, video: false, tags);
    if (item.Position is not { } position)
    {
      tags.Remove.AddRange(ImagePositionTags);
    }
    else
    {
      tags.Put("EXIF:GPSLatitude", Math.Abs(position.Latitude));
      tags.Put("EXIF:GPSLatitudeRef", position.Latitude < 0 ? "S" : "N");
      tags.Put("EXIF:GPSLongitude", Math.Abs(position.Longitude));
      tags.Put("EXIF:GPSLongitudeRef", position.Longitude < 0 ? "W" : "E");
      tags.Put("XMP-exif:GPSLatitude", position.Latitude);
      tags.Put("XMP-exif:GPSLongitude", position.Longitude);
      if (position.Altitude is not { } altitude)
      {
        tags.Remove.AddRange(ImageAltitudeTags);
      }
      else
      {
        var reference = altitude < 0 ? "Below Sea Level" : "Above Sea Level";
        tags.Put("EXIF:GPSAltitude", Math.Abs(altitude));
        tags.Put("EXIF:GPSAltitudeRef", reference);
        tags.Put("XMP-exif:GPSAltitude", Math.Abs(altitude));
        tags.Put("XMP-exif:GPSAltitudeRef", reference);
      }
    }
  }

  private static void VideoTags(ExportItemMetadata item, ExportFilePeople people, bool aiValues, TagSet tags)
  {
    tags.Text(item.Title, "XMP-dc:Title");
    tags.Text(item.Description, "XMP-dc:Description");
    tags.List(KeywordsOf(item, aiValues), "XMP-dc:Subject");
    if (CaptureTime(item) is { } local)
    {
      tags.Put("Keys:CreationDate", Exif(local) + (item.OffsetMinutes is { } offset ? Offset(offset) : string.Empty));
      tags.Put("XMP-photoshop:DateCreated", XmpDate(local, item));
    }

    tags.Text(item.CameraMake, "Keys:Make");
    tags.Text(item.CameraModel, "Keys:Model");
    tags.Text(item.LensModel, "XMP-exifEX:LensModel");
    tags.Number(item.Aperture, "XMP-exif:FNumber");
    tags.Number(item.ExposureTime, "XMP-exif:ExposureTime");
    tags.Number(item.Iso, "XMP-exif:ISO");
    tags.Number(item.FocalLength, "XMP-exif:FocalLength");
    tags.Text(FlashText(item.FlashFired), "XMP-exif:FlashFired");
    XmpPlaceTags(item.Place, tags);
    FilePeopleTags(people, video: true, tags);
    tags.Remove.AddRange(["UserData:GPSCoordinates", "ItemList:GPSCoordinates"]);
    if (item.Position is not { } position)
    {
      tags.Remove.AddRange(["Keys:GPSCoordinates", "XMP-exif:GPSLatitude", "XMP-exif:GPSLongitude"]);
    }
    else
    {
      // Import reads the altitude of a video's coordinates without its sign, so an altitude below the sea is not written.
      var coordinates = position.Altitude is { } altitude && altitude >= 0
          ? string.Create(CultureInfo.InvariantCulture, $"{position.Latitude:R}, {position.Longitude:R}, {altitude:R}")
          : string.Create(CultureInfo.InvariantCulture, $"{position.Latitude:R}, {position.Longitude:R}");
      tags.Put("Keys:GPSCoordinates", coordinates);
      tags.Put("XMP-exif:GPSLatitude", position.Latitude);
      tags.Put("XMP-exif:GPSLongitude", position.Longitude);
    }
  }

  private static void FilePeopleTags(ExportFilePeople people, bool video, TagSet tags)
  {
    if (!video && people.Regions.Count > 0)
    {
      tags.Put("XMP-mwg-rs:RegionInfo", RegionInfo(people.Regions));
    }
    else
    {
      tags.Remove.Add("XMP-mwg-rs:RegionInfo");
    }

    tags.List(people.Names, "XMP-iptcExt:PersonInImage");
    tags.Remove.Add("XMP-MP:RegionInfoMP");
  }

  private static JsonObject RegionInfo(IReadOnlyList<ExportRegion> regions)
  {
    var list = new JsonArray();
    foreach (var region in regions)
    {
      var entry = new JsonObject();
      if (region.Name is not null)
      {
        entry["Name"] = region.Name;
      }

      entry["Type"] = region.Type;
      entry["Area"] = new JsonObject
      {
        ["X"] = region.X,
        ["Y"] = region.Y,
        ["W"] = region.W,
        ["H"] = region.H,
        ["Unit"] = "normalized",
      };
      list.Add(entry);
    }

    return new JsonObject { ["RegionList"] = list };
  }

  private static IReadOnlyList<string> KeywordsOf(ExportItemMetadata item, bool aiValues)
  {
    if (!aiValues || item.AiKeywords.Count == 0)
    {
      return item.Keywords;
    }

    var seen = new HashSet<string>(StringComparer.Ordinal);
    var merged = new List<string>(item.Keywords.Count + item.AiKeywords.Count);
    foreach (var keyword in item.Keywords.Concat(item.AiKeywords))
    {
      var trimmed = keyword.Trim();
      if (trimmed.Length > 0 && seen.Add(ImageReadingVocabularies.LabelKey(trimmed)))
      {
        merged.Add(trimmed);
      }
    }

    return merged;
  }

  private static void ImagePlaceTags(ExportPlaceNames? place, TagSet tags)
  {
    tags.Text(place?.Country, "XMP-photoshop:Country", "IPTC:Country-PrimaryLocationName");
    tags.Text(place?.CountryCode, "XMP-iptcCore:CountryCode");
    tags.Remove.Add("IPTC:Country-PrimaryLocationCode");
    tags.Text(place?.County, "XMP-photoshop:State", "IPTC:Province-State");
    tags.Text(place?.Town, "XMP-photoshop:City", "IPTC:City");
    tags.Text(place?.Local, "XMP-iptcCore:Location", "IPTC:Sub-location");
    LocationCreated(place?.Feature, tags);
  }

  private static void XmpPlaceTags(ExportPlaceNames? place, TagSet tags)
  {
    tags.Text(place?.Country, "XMP-photoshop:Country");
    tags.Text(place?.CountryCode, "XMP-iptcCore:CountryCode");
    tags.Text(place?.County, "XMP-photoshop:State");
    tags.Text(place?.Town, "XMP-photoshop:City");
    tags.Text(place?.Local, "XMP-iptcCore:Location");
    LocationCreated(place?.Feature, tags);
  }

  private static void LocationCreated(string? feature, TagSet tags)
  {
    if (string.IsNullOrEmpty(feature))
    {
      tags.Remove.Add("XMP-iptcExt:LocationCreated");
    }
    else
    {
      tags.Put("XMP-iptcExt:LocationCreated", new JsonObject { ["LocationName"] = feature });
    }
  }

  /// <summary>The capture time to the second, when its precision is a date and time; any other time writes no date tag.</summary>
  private static DateTime? CaptureTime(ExportItemMetadata item) =>
      item.Precision == "datetime"
      && DateTime.TryParseExact(item.CapturedAtLocal, "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)
          ? local
          : null;

  private static string Exif(DateTime local) => local.ToString("yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture);

  private static string XmpDate(DateTime local, ExportItemMetadata item) =>
      Exif(local) + (item.Subsecond is { Length: > 0 } fraction ? "." + fraction : string.Empty) + (item.OffsetMinutes is { } offset ? Offset(offset) : string.Empty);

  /// <summary>Minutes from UTC as <c>+HH:mm</c> or <c>-HH:mm</c>.</summary>
  private static string Offset(int minutes)
  {
    var span = TimeSpan.FromMinutes(Math.Abs(minutes));
    return string.Create(CultureInfo.InvariantCulture, $"{(minutes < 0 ? '-' : '+')}{(int)span.TotalHours:00}:{span.Minutes:00}");
  }

  private static string? FlashText(bool? fired) => fired switch
  {
    true => "True",
    false => "False",
    null => null,
  };

  /// <summary>The tags of one file as they are made: a value goes into <see cref="Set"/>, a value that is null into <see cref="Remove"/>.</summary>
  private sealed class TagSet
  {
    public JsonObject Set { get; } = new();

    public List<string> Remove { get; } = new();

    public void Put(string tag, JsonNode value) => Set[tag] = value;

    public void Text(string? value, params string[] names) => Each(string.IsNullOrEmpty(value) ? null : JsonValue.Create(value), names);

    public void Number(double? value, string name) => Each(value is { } number ? JsonValue.Create(number) : null, name);

    public void Number(int? value, string name) => Each(value is { } number ? JsonValue.Create(number) : null, name);

    /// <summary>A list of text values; an empty list removes the tags.</summary>
    public void List(IReadOnlyList<string> values, params string[] names)
    {
      foreach (var name in names)
      {
        if (values.Count == 0)
        {
          Remove.Add(name);
          continue;
        }

        Set[name] = new JsonArray(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
      }
    }

    private void Each(JsonNode? value, params string[] names)
    {
      foreach (var name in names)
      {
        if (value is null)
        {
          Remove.Add(name);
        }
        else
        {
          Set[name] = value.DeepClone();
        }
      }
    }
  }
}
