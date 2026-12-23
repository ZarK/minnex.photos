using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Minnex.Photos.Sidecar;

/// <summary>Evidence documents and the evidence mapping over precise exiftool groups and copy numbers.</summary>
internal static partial class MetadataToolFieldMapperTests
{
  private const int SampleEvidenceVersion = 3;
  private const string SampleModifiedTime = "2021-07-05T01:05:09.000Z";

  // Pins the mapping output of every sample together with the mapping version. A change here
  // means the mapping produces something else: raise MetadataEvidenceMapper.Version with it.
  private const string MappingOutputSha256 = "4a66fabdd04b0aec9f7d0822b75320b610dde46e6462778c6eb1f650212710fe";

  private static readonly string FileSystemRoot = Path.GetPathRoot(Path.GetTempPath())!;
  private static readonly string PictureFolder = Path.Combine(FileSystemRoot, "Users", "owner", "Pictures", "2021");
  private static readonly string TakeoutFolder = Path.Combine(FileSystemRoot, "Takeout", "Photos from 2019");
  private static readonly string DayFolder = Path.Combine(FileSystemRoot, "images", "italy", "2007", "08", "03");

  private static readonly IReadOnlyDictionary<string, string> SampleTools = new Dictionary<string, string>(StringComparer.Ordinal)
  {
    ["ffprobe"] = "8.1.2",
    ["exiftool"] = "13.59",
  };

  private sealed record SampleSidecar(string FileName, string Type, SidecarForm Form, string Status, string? Reader, string? Payload);

  private sealed record EvidenceSample(
          string Name,
          string MediaPath,
          string SourceFolderRoot,
          string FileFormat,
          string? Exiftool,
          string? Ffprobe,
          IReadOnlyList<SampleSidecar> Sidecars,
          string? Created,
          IReadOnlyList<EvidenceNote> Notes);

  private static void RunEvidenceMapping()
  {
    MapsPhoneJpegFromPreciseGroups();
    MapsRawScanAndHeicRows();
    MapsVideoDatesFromEmbeddedGroupsAndFfprobe();
    MapsXmpSidecarsTakeoutAndApplePayloads();
    MapsIptcDigitizedFlashPixAndGpsDates();
    NormalizesTheNewValueTypes();
    DropsThumbnailRawGpsAndSidecarNoiseSources();
    TranslatesEverySourceOfTheFamilyZeroMapping();
    PairsDimensionsAndCoordinatesBySource();
    MapsFileTimesAsLastUtcCandidates();
    ReadsFolderDatesAboveTheImportRoot();
    GivesEveryCandidateAStableUniqueAddress();
    KeepsLocalPathsOutOfTheStoredDocument();
    KeepsTheFirstValueOfARepeatedKey();
    KeepsEveryCopyOfARepeatedTagAndMapsThePrimaryOne();
    TakesTheTiffMainImageFromTheLargestOfIfd0AndTheSubIfds();
    SuppressesRedundantOsxPhotosSidecarTimestampsAndDemotesStandaloneOsxPhotosXmp();
    CatalogsEveryRowAndParserSource();
    PinsTheMappingOutputOfAllSamples();
  }

  private static void MapsPhoneJpegFromPreciseGroups()
  {
    var mapped = MapSample(Samples().Single(sample => sample.Name == "phone-jpeg"));

    var captured = Candidate(mapped, "Composite:SubSecDateTimeOriginal");
    Require(captured.NormalizedName == "timestamp" && captured.SourceCategory == "composite", "The sub-second capture date should be a composite timestamp candidate.");
    Require(captured.NormalizedValue == "2021-07-04T18:05:09-05:00", $"The capture date should keep its offset, got {captured.NormalizedValue}.");
    Require(Candidate(mapped, "ExifIFD:DateTimeOriginal").NormalizedValue == "2021-07-04T18:05:09", "EXIF capture dates without an offset keep their clock time.");
    Require(Candidate(mapped, "IFD0:ModifyDate").ConfidenceHint == 0.7, "The modify date is a low-confidence timestamp candidate.");
    Require(Candidate(mapped, "Composite:GPSLatitude").NormalizedValue == "-12.0464" && Candidate(mapped, "Composite:GPSLongitude").NormalizedValue == "-77.0428", "Signed composite coordinates should be the GPS candidates.");
    var altitude = Candidate(mapped, "Composite:GPSAltitude");
    Require(altitude.NormalizedName == "altitude" && altitude.NormalizedValue == "-4.2", "An altitude below sea level should be negative.");
    Require(Candidate(mapped, "IFD0:Make").NormalizedValue == "Apple" && Candidate(mapped, "IFD0:Model").SourceCategory == "exif", "Camera make and model come from IFD0.");
    Require(Candidate(mapped, "ExifIFD:LensModel").NormalizedName == "lens_model", "The lens model should be a candidate.");
    Require(Candidate(mapped, "ExifIFD:FNumber").NormalizedValue == "1.6" && Candidate(mapped, "ExifIFD:FNumber").NormalizedName == "aperture", "The f-number is the aperture.");
    Require(Candidate(mapped, "ExifIFD:ExposureTime").NormalizedValue == "0.008333333333", "The exposure time keeps its value.");
    Require(Candidate(mapped, "ExifIFD:ISO").NormalizedValue == "64" && Candidate(mapped, "ExifIFD:ISO").ValueType == "number", "ISO is a whole number.");
    Require(Candidate(mapped, "ExifIFD:FocalLength").NormalizedValue == "4.2", "The focal length is in millimetres as recorded.");
    var flash = Candidate(mapped, "ExifIFD:Flash");
    Require(flash.NormalizedName == "flash_fired" && flash.NormalizedValue == "1" && flash.RawValue == "25", "Flash code 25 means the flash fired.");
    Require(mapped.Candidates.Single(field => field.NormalizedName == "orientation").Source == "IFD0:Orientation", "Only the main image orientation is a candidate.");
    Require(Candidate(mapped, "File:ImageWidth").NormalizedValue == "320" && Candidate(mapped, "ExifIFD:ExifImageWidth").NormalizedValue == "4032", "Both width sources are candidates.");
    Require(Candidate(mapped, "File:MIMEType").NormalizedValue == "image/jpeg" && Candidate(mapped, "File:FileType").NormalizedName == "file_type", "MIME type and file type come from the File group.");
    Require(mapped.Candidates.All(field => field.SourceFile == "IMG_0412.JPG" && field.RecordRelationship == "primary_file"), "Media candidates name the media file, never its path.");
    Require(mapped.Candidates.Single(field => field.SourceCategory == "folder").Source == "folder:year", "The folder date should come from the 2021 folder.");
    Require(mapped.Warnings.First().WarningType == "tool_stderr_output", "Stored notes come first among the warnings.");
    var profile = mapped.TechnicalProfile.ToDictionary(row => row.PropertyName, row => row);
    Require(profile["orientation"].Source == "IFD0:Orientation" && profile["embedded_preview_present"].Source.StartsWith("IFD1:", StringComparison.Ordinal), "The technical profile reads the main image orientation and finds the thumbnail in any group.");
    Require(profile["corrected_width"].PropertyValue == "240" && profile["corrected_height"].PropertyValue == "320", "Orientation 6 swaps the corrected dimensions.");
    Require(profile["color_space"].Source == "ExifIFD:ColorSpace", "The color space comes from the EXIF IFD.");
  }

  private static void MapsRawScanAndHeicRows()
  {
    var nef = MapSample(Samples().Single(sample => sample.Name == "nef"));
    Require(Candidate(nef, "IFD0:DateTimeOriginal").SourceCategory == "exif" && Candidate(nef, "ExifIFD:DateTimeOriginal").NormalizedValue == "2005-09-24T13:23:28", "NEF capture dates come from IFD0 and the EXIF IFD.");
    Require(Candidate(nef, "SubIFD:ImageWidth").NormalizedValue == "2496" && Candidate(nef, "SubIFD:ImageHeight").NormalizedValue == "1648", "The full-size SubIFD image is the NEF width and height candidate.");
    Require(!nef.Candidates.Any(field => field.Source.StartsWith("IFD0:Image", StringComparison.Ordinal)), "The 160 px IFD0 preview is no size candidate beside the larger SubIFD image.");
    Require(!nef.Candidates.Any(field => field.Source.StartsWith("Nikon:", StringComparison.Ordinal)), "Maker-note ISO pairs are not candidates.");
    var nefProfile = nef.TechnicalProfile.ToDictionary(row => row.PropertyName, row => row);
    Require(nefProfile["compression_method"].Source == "IFD0:Compression" && nefProfile["embedded_preview_present"].Source == "Composite:PreviewImage", "RAW compression comes from IFD0 and the preview is found in any group.");
    Require(nefProfile["corrected_width"].PropertyValue == "2496" && nefProfile["corrected_height"].PropertyValue == "1648", "Without another size the TIFF main image gives the corrected dimensions.");

    var crw = MapSample(Samples().Single(sample => sample.Name == "crw"));
    var crwDate = Candidate(crw, "CanonRaw:DateTimeOriginal");
    Require(crwDate.SourceCategory == "makernotes" && crwDate.NormalizedValue == "2003-10-08T06:22:52", "The CRW capture date comes from the CanonRaw group.");
    Require(Candidate(crw, "CanonRaw:Make").NormalizedValue == "Canon" && Candidate(crw, "CanonRaw:Model").NormalizedValue == "Canon PowerShot G1", "CRW make and model come from the CanonRaw group.");
    var iso = Candidate(crw, "Composite:ISO");
    Require(iso.NormalizedName == "iso" && iso.NormalizedValue == "50" && iso.ConfidenceHint < Candidate(crw, "Composite:Aperture").ConfidenceHint, "The computed ISO is the lowest-ranked ISO candidate.");
    Require(Candidate(crw, "Composite:ShutterSpeed").NormalizedName == "exposure_time", "The computed shutter speed is an exposure-time candidate.");

    var scan = MapSample(Samples().Single(sample => sample.Name == "tiff-scan"));
    var scanDate = Candidate(scan, "XMP-exif:DateTimeOriginal");
    Require(scanDate.SourceCategory == "xmp" && scanDate.NormalizedValue == "1998-08-14T16:20:00", "Embedded XMP capture dates are candidates.");
    Require(Candidate(scan, "XMP-aux:Lens").NormalizedName == "lens_model" && Candidate(scan, "XMP-tiff:Make").SourceCategory == "xmp", "Embedded XMP lens and camera are candidates.");
    Require(Candidate(scan, "XMP-exif:FlashFired").NormalizedValue == "0" && Candidate(scan, "XMP-exif:FlashFired").ValueType == "boolean", "FlashFired false is 0.");
    Require(Candidate(scan, "XMP-exif:ISO").NormalizedValue == "400" && Candidate(scan, "XMP-exif:FNumber").NormalizedValue == "1.8", "Embedded XMP camera settings are candidates.");
    Require(Candidate(scan, "XMP-dc:Title").SourceCategory == "xmp" && Candidate(scan, "XMP-dc:Title").RecordRelationship == "primary_file", "Embedded XMP rows keep the xmp category.");
    Require(scan.Candidates.Single(field => field.SourceCategory == "folder").Source == "folder:year", "The scan folder gives a year.");

    var heic = MapSample(Samples().Single(sample => sample.Name == "heic"));
    Require(Candidate(heic, "Composite:SubSecDateTimeOriginal").NormalizedValue == "2022-12-03T11:47:21+01:00", "HEIC capture dates keep their offset.");
    Require(Candidate(heic, "ExifIFD:Flash").NormalizedValue == "0", "Flash code 16 means the flash did not fire.");
    Require(!heic.Candidates.Any(field => field.SourceCategory == "quicktime"), "HEIC container tags are not date candidates.");
    var heicProfile = heic.TechnicalProfile.ToDictionary(row => row.PropertyName, row => row);
    Require(heicProfile["icc_color_space"].Source == "ICC-header:ColorSpaceData" && heicProfile["icc_profile_description"].PropertyValue == "Display P3", "ICC rows read the precise ICC groups.");
    Require(heicProfile["icc_profile_present"].SourceCategory == "icc_profile" && heicProfile["container_brand"].PropertyValue == "heic", "The ICC signal and the container brand are found.");

    var hdr = MetadataTechnicalProfileMapper.MapExiftool(DiscoveredRow(Samples()[0]), Json("""{ "XMP-crs:HDREditMode": 0, "Canon:HDR": 1 }"""), "IMG.CR3", includeCorrectedDimensions: true)
            .Evidence.Single(row => row.PropertyName == "hdr_indicator");
    Require(hdr.Source == "Canon:HDR" && hdr.PropertyValue == "1" && hdr.SourceCategory == "canon", "The HDR indicator is the maker-note tag named HDR, in any group.");
  }

  private static void MapsVideoDatesFromEmbeddedGroupsAndFfprobe()
  {
    var mov = MapSample(Samples().Single(sample => sample.Name == "iphone-mov"));
    var keysDate = Candidate(mov, "Keys:CreationDate");
    Require(keysDate.SourceCategory == "quicktime" && keysDate.NormalizedValue == "2019-06-15T14:32:00+02:00", "The Keys capture date keeps its offset.");
    var movieDate = Candidate(mov, "QuickTime:CreateDate");
    Require(movieDate.NormalizedValue == "2019-06-15T12:32:00Z" && movieDate.ValueType == "datetime", $"The QuickTime movie date is UTC, got {movieDate.NormalizedValue}.");
    Require(Candidate(mov, "Keys:Make").NormalizedValue == "Apple" && Candidate(mov, "Keys:Model").SourceCategory == "quicktime", "Video make and model come from the Keys group.");
    Require(Candidate(mov, "Composite:GPSLatitude").NormalizedValue == "59.9127" && Candidate(mov, "Composite:GPSAltitude").NormalizedValue == "12.3", "Video GPS comes from the composite coordinates.");
    Require(Candidate(mov, "QuickTime:Duration").NormalizedName == "duration" && Candidate(mov, "ffprobe:format.duration").NormalizedValue == "81.541667", "Both durations are candidates.");
    Require(Candidate(mov, "File:MIMEType").NormalizedValue == "video/quicktime", "Videos get their MIME type from exiftool.");
    Require(Candidate(mov, "ffprobe:streams.video.width").NormalizedValue == "640" && Candidate(mov, "ffprobe:streams.video.width").SourceCategory == "container", "ffprobe rows keep the container category.");
    Require(mov.Candidates.Select(field => field.ExtractedByAdapter).SkipWhile(adapter => adapter == "exiftool").TakeWhile(adapter => adapter == "ffprobe").Count() == 6, "ffprobe rows follow the exiftool rows.");
    Require(!mov.Candidates.Any(field => field.Source.StartsWith("Track", StringComparison.Ordinal)), "Track sizes are not candidates.");
    var corrected = mov.TechnicalProfile.Where(row => row.PropertyName == "corrected_width").ToArray();
    Require(corrected.Length == 1 && corrected[0].ExtractedByAdapter == "ffprobe", "A video's corrected dimensions come from ffprobe only.");
    Require(mov.TechnicalProfile.Any(row => row.PropertyName == "container_brand" && row.ExtractedByAdapter == "exiftool"), "The exiftool profile rows of a video are kept.");

    var avi = MapSample(Samples().Single(sample => sample.Name == "avi"));
    var aviDate = Candidate(avi, "RIFF:DateTimeOriginal");
    Require(aviDate.SourceCategory == "riff" && aviDate.NormalizedValue == "2007-04-09T10:11:12", "The RIFF capture date is a candidate.");
    Require(Candidate(avi, "RIFF:ImageWidth").SourceCategory == "riff" && Candidate(avi, "File:ImageWidth").SourceCategory == "file", "AVI sizes come from the File and RIFF groups.");
    Require(Candidate(avi, "ffprobe:streams.video.width").ConfidenceHint > Candidate(avi, "File:ImageWidth").ConfidenceHint, "The decoder's size ranks above the header sizes by confidence.");
  }

  private static void MapsXmpSidecarsTakeoutAndApplePayloads()
  {
    var mapped = MapSample(Samples().Single(sample => sample.Name == "sidecars"));
    var full = mapped.Candidates.Where(field => field.SourceFile == "IMG_4521.JPG.xmp").ToArray();
    Require(full.Length > 0 && full.All(field => field.SourceCategory == "xmp_sidecar" && field.RecordRelationship == "sidecar" && field.ExtractedByAdapter == "exiftool"), "Full-form sidecar candidates have category xmp_sidecar and relationship sidecar.");
    Require(full.All(field => field.FieldId.StartsWith($"{SampleEvidenceVersion}/IMG_4521.JPG.xmp/", StringComparison.Ordinal)), "Sidecar addresses name the sidecar file.");
    var created = full.Single(field => field.Source == "XMP-photoshop:DateCreated");
    Require(created.NormalizedValue == "2019-06-15T14:32:00+02:00", "The sidecar capture date keeps its offset.");
    Require(full.Single(field => field.Source == "XMP-xmp:CreateDate").NormalizedValue == "2019-06-15T14:32:00", "The sidecar create date is a candidate.");
    Require(full.Single(field => field.Source == "XMP-xmp:ModifyDate").ConfidenceHint == 0.6, "The sidecar modify date is the weakest embedded date.");
    Require(full.Single(field => field.Source == "XMP-dc:Title").NormalizedValue == "Beach day", "The sidecar title is a candidate.");
    var keywords = full.Where(field => field.Source == "XMP-dc:Subject").ToArray();
    Require(keywords.Select(field => field.NormalizedValue).SequenceEqual(new[] { "family", "beach", "summer" }), "Every sidecar keyword is a candidate, in order.");
    Require(full.Single(field => field.Source == "XMP-xmp:Rating").NormalizedValue == "4", "The sidecar rating is a candidate.");
    Require(full.Single(field => field.Source == "XMP-exif:GPSLongitude").NormalizedValue == "-10.7461", "Sidecar coordinates keep their sign.");
    Require(full.Single(field => field.Source == "Composite:GPSAltitude").NormalizedName == "altitude", "The sidecar composite altitude is a candidate.");
    Require(full.Single(field => field.Source == "XMP-exifEX:LensModel").NormalizedName == "lens_model", "The sidecar lens is a candidate.");
    Require(!full.Any(field => field.Source.StartsWith("File:", StringComparison.Ordinal) || field.Source.StartsWith("System:", StringComparison.Ordinal) || field.Source.StartsWith("ExifTool:", StringComparison.Ordinal)), "The sidecar's own File, System and ExifTool tags are never candidates.");

    var sameStem = mapped.Candidates.Where(field => field.SourceFile == "IMG_4521.xmp").ToArray();
    Require(sameStem.Length == 3 && sameStem.All(field => field.SourceCategory == "xmp_sidecar"), "Both sidecar forms share the xmp_sidecar category.");
    Require(sameStem.Single(field => field.Source == "XMP-exif:FlashFired").NormalizedValue == "1", "FlashFired True is 1.");
    Require(mapped.Warnings.Count(warning => warning.WarningType == "conflicting_sidecar_forms" && warning.Source == "xmp") == 1, "Two XMP forms give one conflicting-forms warning.");
    Require(mapped.Warnings.First().WarningType == "sidecar_signature_mismatch" && mapped.Warnings.First().SourceFile == "IMG_4521.json", "The stored sidecar note comes first, with the file name only.");
    var toolWarnings = mapped.Warnings.Where(warning => warning.WarningType == "tool_reported_warning").ToArray();
    Require(toolWarnings.Length == 2 && toolWarnings[0].SourceFile == "IMG_4521.JPG" && toolWarnings[1].SourceFile == "IMG_4521.xmp", "exiftool warnings of the media file and of each read XMP sidecar are derived.");

    var takeout = mapped.Candidates.Where(field => field.SourceCategory == "takeout").ToArray();
    Require(takeout.Single(field => field.Source == "takeout:photoTakenTime.timestamp").NormalizedValue == "2019-06-15T14:32:00Z", "The Takeout capture time maps from the stored payload.");
    Require(takeout.All(field => field.SourceFile == "IMG_4521.JPG.json" && field.RecordRelationship == "sidecar"), "Takeout candidates name the sidecar file.");
    Require(takeout.Count(field => field.NormalizedName == "latitude") == 2, "Both Takeout coordinate blocks are candidates.");

    var apple = mapped.Candidates.Where(field => field.SourceCategory == "apple_plist").ToArray();
    Require(apple.Select(field => field.Source).SequenceEqual(new[] { "apple_plist:capturedate", "apple_plist:latitude", "apple_plist:longitude", "apple_plist:orientation", "apple_plist:adjustmenteditorbundleid" }), "Apple sources use the lower-case key whatever the file's case.");
    Require(apple[0].NormalizedValue == "2019-06-15T12:32:00+00:00" && apple[0].RawValue == "2019-06-15T12:32:00Z", "Apple values are unchanged by the source rename.");

    Require(mapped.Sidecars.Select(sidecar => (sidecar.SidecarPath, sidecar.SourceCategory, sidecar.Relationship, sidecar.Status)).SequenceEqual(new[]
    {
      ("IMG_4521.xmp", "xmp_sidecar", "companion_same_stem", "read"),
      ("IMG_4521.JPG.xmp", "xmp_sidecar", "companion_full_filename", "read"),
      ("IMG_4521.json", "takeout", "companion_same_stem", "warning"),
      ("IMG_4521.JPG.json", "takeout", "companion_full_filename", "read"),
      ("IMG_4521.plist", "apple_plist", "companion_same_stem", "read"),
    }), "Sidecar rows list every detected sidecar by name in detection order.");
  }

  private static void MapsIptcDigitizedFlashPixAndGpsDates()
  {
    var iptc = MapSample(Samples().Single(sample => sample.Name == "iptc-jpeg"));
    var created = Candidate(iptc, "Composite:DateTimeCreated");
    Require(created.NormalizedName == "timestamp" && created.SourceCategory == "composite" && created.NormalizedValue == "2011-03-19T11:44:54", "The IPTC date and time created are one capture date.");
    Require(Candidate(iptc, "Composite:DateTimeOriginal").NormalizedValue == "2011-03-19T11:44:54" && Candidate(iptc, "Composite:DateTimeOriginal").ConfidenceHint < created.ConfidenceHint, "exiftool's DateTimeOriginal from the IPTC dates is a lower candidate.");
    var day = Candidate(iptc, "IPTC:DateCreated");
    Require(day.SourceCategory == "iptc" && day.NormalizedValue == "2011-03-19T00:00:00" && day.RawValue == "2011:03:19", "The IPTC date alone is a capture day without a time.");
    Require(!iptc.Candidates.Any(field => field.Source == "IPTC:TimeCreated"), "A time without its date is no candidate.");

    var fpx = MapSample(Samples().Single(sample => sample.Name == "fpx"));
    var fpxDate = Candidate(fpx, "FlashPix:CreateDate");
    Require(fpxDate.SourceCategory == "flashpix" && fpxDate.NormalizedValue == "2003-02-19T01:49:08", "The FlashPix creation date is a capture-date candidate.");
    Require(!fpx.Candidates.Any(field => field.Source is "FlashPix:ModifyDate" or "FlashPix:LastPrinted"), "FlashPix modify and print dates are not candidates.");

    var digitized = Candidate(MapExiftoolOutput("000000554838.jpg", """{ "XMP-exif:DateTimeDigitized": "2011:03:04 12:51:40-07:00" }"""), "XMP-exif:DateTimeDigitized");
    Require(digitized.SourceCategory == "xmp" && digitized.NormalizedValue == "2011-03-04T12:51:40-07:00", "The XMP digitized date keeps its offset.");

    var gps = Candidate(MapExiftoolOutput("001.jpg", """{ "ExifIFD:DateTimeOriginal": "2010:09:27 18:23:45", "GPS:GPSTimeStamp": "01:23:45", "Composite:GPSDateTime": "2010:09:28 01:23:45Z" }"""), "Composite:GPSDateTime");
    Require(gps.SourceCategory == "composite" && gps.NormalizedValue == "2010-09-28T01:23:45+00:00" && gps.ConfidenceHint < 0.7, "The GPS time is a low UTC capture-date candidate.");

    // A Galaxy S II of 2011 counted the year from 1900 and the month from 0: taken 13 July 2011 at 18:10 in Norway.
    var counted = MapExiftoolOutput("111-June-13_16-10-38.jpg", """{ "IFD0:Make": "SAMSUNG", "IFD0:Model": "GT-I9100", "IFD0:ModifyDate": "2011:07:13 18:10:42", "ExifIFD:DateTimeOriginal": "2011:06:13 16:10:38", "ExifIFD:CreateDate": "2011:06:13 16:10:38", "Composite:SubSecDateTimeOriginal": "2011:06:13 16:10:38.00", "Composite:GPSDateTime": "0111:06:13 16:10:38Z" }""");
    Require(Candidate(counted, "Composite:GPSDateTime").NormalizedValue == "2011-07-13T16:10:38+00:00", "A GPS date counted from 1900 and month 0 is read as the UTC time it was.");
    foreach (var source in new[] { "ExifIFD:DateTimeOriginal", "ExifIFD:CreateDate", "Composite:SubSecDateTimeOriginal" })
    {
      Require(Candidate(counted, source).NormalizedValue == "2011-07-13T18:10:42", $"{source}: a camera date that is the GPS fix becomes the time the phone saved the shot.");
    }

    Require(Candidate(counted, "IFD0:ModifyDate").NormalizedValue == "2011-07-13T18:10:42", "The save time is kept as written.");
    var unsaved = MapExiftoolOutput("111-June-13.jpg", """{ "ExifIFD:DateTimeOriginal": "2011:06:13 16:10:38", "Composite:GPSDateTime": "0111:06:13 16:10:38Z" }""");
    Require(Candidate(unsaved, "ExifIFD:DateTimeOriginal").NormalizedValue == "2011-07-13T16:10:38+00:00", "Without a save time, the camera date is the corrected UTC time.");
    var resaved = MapExiftoolOutput("111-June-13.jpg", """{ "IFD0:ModifyDate": "2014:02:01 10:00:00", "ExifIFD:DateTimeOriginal": "2011:06:13 16:10:38", "Composite:GPSDateTime": "0111:06:13 16:10:38Z" }""");
    Require(Candidate(resaved, "ExifIFD:DateTimeOriginal").NormalizedValue == "2011-07-13T16:10:38+00:00", "A file saved again later keeps the corrected UTC time, not the later save.");
    var kept = MapExiftoolOutput("001.jpg", """{ "ExifIFD:DateTimeOriginal": "2011:06:13 16:10:38", "Composite:GPSDateTime": "2011:06:13 16:10:38Z" }""");
    Require(Candidate(kept, "ExifIFD:DateTimeOriginal").NormalizedValue == "2011-06-13T16:10:38", "A file with a whole GPS year keeps its camera dates.");
  }

  private static void NormalizesTheNewValueTypes()
  {
    Require(Normalize("datetime", "\"2019:06:15 12:32:00Z\"") == "2019-06-15T12:32:00+00:00", "A trailing Z is +00:00.");
    Require(Normalize("datetime", "\"2019:06:15 12:32:00.250Z\"") == "2019-06-15T12:32:00+00:00", "A trailing Z after sub-seconds is +00:00.");
    Require(Normalize("datetime_utc", "\"2019:06:15 12:32:00\"") == "2019-06-15T12:32:00Z", "A UTC date without an offset gets Z.");
    Require(Normalize("datetime_utc", "\"2019:06:15 14:32:00+02:00\"") == "2019-06-15T14:32:00+02:00", "A UTC-typed date keeps an explicit offset.");
    Require(Normalize("datetime_utc", "\"2019:06:15\"") == "2019-06-15T00:00:00", "A date-only value gets no time zone.");
    Require(Normalize("datetime", "\"2019-06-15T14:32:00\"") == "2019-06-15T14:32:00", "A value without an offset never takes this machine's time zone.");
    Require(Normalize("integer", "\"100 200\"") == "100", "Integer takes the first number in the text.");
    Require(Normalize("integer", "406.35") == "406" && Normalize("integer", "406.6") == "407", "Integer rounds a decimal value, never cutting it off.");
    Require(Normalize("integer", "-1") == "-1", "A rejected rating stays -1.");
    Require(Normalize("flash", "16") == "0" && Normalize("flash", "25") == "1" && Normalize("flash", "\"9\"") == "1", "Flash is the fired bit of the code.");
    Require(Normalize("boolean", "true") == "1" && Normalize("boolean", "\"False\"") == "0" && Normalize("boolean", "1") == "1" && Normalize("boolean", "\"0\"") == "0", "Booleans are 1 or 0.");
    Require(NormalizeWarning("boolean", "\"maybe\"") == "invalid_boolean_value", "Other boolean text is invalid.");
    Require(NormalizeWarning("integer", "\"n/a\"") == "invalid_numeric_value" && NormalizeWarning("flash", "\"-3\"") == "invalid_numeric_value", "Integers and flash codes need a number.");
    Require(NormalizeWarning("datetime_utc", "\"0000:00:00 00:00:00\"") == "invalid_datetime_value", "Zero dates are invalid for every date type.");
    var reported = Samples().SelectMany(sample => MapSample(sample).Candidates).Select(field => field.ValueType).ToHashSet(StringComparer.Ordinal);
    Require(reported.IsSubsetOf(new[] { "string", "number", "datetime", "coordinate", "boolean" }), $"Candidates report only the known value types, got {string.Join(", ", reported)}.");
  }

  private static void DropsThumbnailRawGpsAndSidecarNoiseSources()
  {
    const string exiftool = """
            {
              "SourceFile": "a.jpg",
              "GPS:GPSLatitude": 59.9,
              "GPS:GPSLongitude": 10.7,
              "IFD1:ImageWidth": 160,
              "IFD1:ImageHeight": 120,
              "IFD1:Orientation": 6,
              "IFD1:ModifyDate": "2019:06:15 14:32:00",
              "SubIFD:ImageWidth": 4000,
              "SubIFD1:ImageWidth": 2000,
              "SubIFD1:Orientation": 8,
              "ExifIFD:Orientation": 3,
              "Track1:ImageWidth": 640,
              "Keys:GPSCoordinates": "59.9 10.7 12",
              "Nikon:ISO": "0 200",
              "Canon:FNumber": 2.8
            }
            """;
    var sample = new EvidenceSample("drops", Path.Combine(FileSystemRoot, "drops", "a.jpg"), FileSystemRoot, "jpg", exiftool, null, new[]
    {
      new SampleSidecar("a.jpg.xmp", "xmp", SidecarForm.FullFilename, "read", "exiftool", """
              { "ExifTool:ExifToolVersion": 13.59, "File:FileType": "XMP", "File:MIMEType": "application/rdf+xml", "System:FileSize": 12, "IFD0:Make": "Canon", "Composite:GPSLatitude": 59.9 }
              """),
    }, null, Array.Empty<EvidenceNote>());

    var mapped = MapSample(sample);

    var fromTools = mapped.Candidates.Where(field => field.ExtractedByAdapter == "exiftool").ToArray();
    Require(fromTools.Length == 0, $"Unsigned GPS, thumbnail and sub-image tags, other orientations and sidecar noise give no candidate, got {string.Join(", ", fromTools.Select(field => field.Source))}.");
    Require(!mapped.TechnicalProfile.Any(row => row.PropertyName == "orientation"), "Orientations outside IFD0 and XMP-tiff are not technical orientation rows either.");
  }

  /// <summary>
  /// Every source the family-0 mapping (<c>-G</c>) read, with the candidate name it gave, translates to
  /// the precise keys that carried it in the corpora; only the unsigned GPS pair is dropped.
  /// </summary>
  private static void TranslatesEverySourceOfTheFamilyZeroMapping()
  {
    var translation = new (string Source, string Field, string[] Keys)[]
    {
      ("EXIF:DateTimeOriginal", "timestamp", new[] { "ExifIFD:DateTimeOriginal", "IFD0:DateTimeOriginal" }),
      ("Composite:SubSecDateTimeOriginal", "timestamp", new[] { "Composite:SubSecDateTimeOriginal" }),
      ("EXIF:CreateDate", "timestamp", new[] { "ExifIFD:CreateDate" }),
      ("XMP:CreateDate", "timestamp", new[] { "XMP-xmp:CreateDate" }),
      ("XMP:DateCreated", "timestamp", new[] { "XMP-photoshop:DateCreated" }),
      ("QuickTime:CreateDate", "timestamp", new[] { "QuickTime:CreateDate" }),
      ("EXIF:ModifyDate", "timestamp", new[] { "IFD0:ModifyDate" }),
      ("Composite:GPSLatitude", "latitude", new[] { "Composite:GPSLatitude" }),
      // Unsigned with -n; the hemisphere is in a separate reference tag and Composite:GPS* holds the signed value.
      ("EXIF:GPSLatitude", "latitude", Array.Empty<string>()),
      ("XMP:GPSLatitude", "latitude", new[] { "XMP-exif:GPSLatitude" }),
      ("Composite:GPSLongitude", "longitude", new[] { "Composite:GPSLongitude" }),
      ("EXIF:GPSLongitude", "longitude", Array.Empty<string>()),
      ("XMP:GPSLongitude", "longitude", new[] { "XMP-exif:GPSLongitude" }),
      ("EXIF:Make", "camera_make", new[] { "IFD0:Make", "ExifIFD:Make" }),
      ("XMP:Make", "camera_make", new[] { "XMP-tiff:Make" }),
      ("EXIF:Model", "camera_model", new[] { "IFD0:Model", "ExifIFD:Model" }),
      ("XMP:Model", "camera_model", new[] { "XMP-tiff:Model" }),
      ("EXIF:Orientation", "orientation", new[] { "IFD0:Orientation" }),
      ("File:ImageWidth", "image_width", new[] { "File:ImageWidth" }),
      ("EXIF:ImageWidth", "image_width", new[] { "SubIFD:ImageWidth", "IFD0:ImageWidth" }),
      ("EXIF:ExifImageWidth", "image_width", new[] { "ExifIFD:ExifImageWidth" }),
      ("File:ImageHeight", "image_height", new[] { "File:ImageHeight" }),
      ("EXIF:ImageHeight", "image_height", new[] { "SubIFD:ImageHeight", "IFD0:ImageHeight" }),
      ("EXIF:ExifImageHeight", "image_height", new[] { "ExifIFD:ExifImageHeight" }),
      ("PNG:ImageWidth", "image_width", new[] { "PNG:ImageWidth" }),
      ("PNG:ImageHeight", "image_height", new[] { "PNG:ImageHeight" }),
      ("GIF:ImageWidth", "image_width", new[] { "GIF:ImageWidth" }),
      ("GIF:ImageHeight", "image_height", new[] { "GIF:ImageHeight" }),
      ("RIFF:ImageWidth", "image_width", new[] { "RIFF:ImageWidth" }),
      ("RIFF:ImageHeight", "image_height", new[] { "RIFF:ImageHeight" }),
      ("File:MIMEType", "mime_type", new[] { "File:MIMEType" }),
      ("File:FileType", "file_type", new[] { "File:FileType" }),
      ("QuickTime:Duration", "duration", new[] { "QuickTime:Duration" }),
      ("XMP:Title", "title", new[] { "XMP-dc:Title" }),
      ("IPTC:ObjectName", "title", new[] { "IPTC:ObjectName" }),
      ("XMP:Description", "description", new[] { "XMP-dc:Description" }),
      ("IPTC:Caption-Abstract", "description", new[] { "IPTC:Caption-Abstract" }),
      ("XMP:Subject", "keywords", new[] { "XMP-dc:Subject" }),
      ("IPTC:Keywords", "keywords", new[] { "IPTC:Keywords" }),
      ("XMP:Rating", "rating", new[] { "XMP-xmp:Rating" }),
    };
    var dropped = new HashSet<string>(StringComparer.Ordinal) { "EXIF:GPSLatitude", "EXIF:GPSLongitude" };

    Require(translation.Select(entry => entry.Source).Distinct(StringComparer.Ordinal).Count() == 40, "The table lists the 40 sources of the family-0 mapping once each.");
    foreach (var (source, field, keys) in translation)
    {
      if (keys.Length == 0)
      {
        Require(dropped.Contains(source), $"The family-0 source {source} is neither mapped nor a listed drop.");
        continue;
      }

      foreach (var key in keys)
      {
        Require(
                MetadataEvidenceMapper.SourceCatalog.Any(entry => entry.Source == key && entry.Field == field),
                $"The family-0 source {source} translates to {key}, which mapping version 1 does not map to {field}.");
      }
    }
  }

  private static void PairsDimensionsAndCoordinatesBySource()
  {
    Require(MetadataEvidenceMapper.PairedSource("ExifIFD:ExifImageWidth") == "ExifIFD:ExifImageHeight", "The EXIF IFD width pairs with the EXIF IFD height, not with IFD0.");
    Require(MetadataEvidenceMapper.PairedSource("IFD0:ImageHeight") == "IFD0:ImageWidth", "The IFD0 height pairs with the IFD0 width.");
    Require(MetadataEvidenceMapper.PairedSource("SubIFD:ImageHeight") == "SubIFD:ImageWidth", "The SubIFD height pairs with the SubIFD width.");
    Require(MetadataEvidenceMapper.PairedSource("takeout:geoData.latitude") == "takeout:geoData.longitude", "Takeout coordinates pair within their block.");
    Require(MetadataEvidenceMapper.PairedSource("ExifIFD:ISO") is null, "Other sources have no pair.");
    var partners = new Dictionary<string, string>(StringComparer.Ordinal)
    {
      ["image_width"] = "image_height",
      ["image_height"] = "image_width",
      ["latitude"] = "longitude",
      ["longitude"] = "latitude",
    };
    foreach (var entry in MetadataEvidenceMapper.SourceCatalog.Where(entry => partners.ContainsKey(entry.Field)))
    {
      var pair = MetadataEvidenceMapper.PairedSource(entry.Source);
      Require(
              pair is not null && MetadataEvidenceMapper.SourceCatalog.Any(other => other.Source == pair && other.Field == partners[entry.Field] && other.Category == entry.Category),
              $"{entry.Source} ({entry.Category}) has no {partners[entry.Field]} pair of the same category.");
    }
  }

  private static void MapsFileTimesAsLastUtcCandidates()
  {
    var mapped = MapSample(Samples().Single(sample => sample.Name == "phone-jpeg"));
    var fileTimes = mapped.Candidates.TakeLast(2).ToArray();
    Require(fileTimes[0].Source == "filesystem:modified" && fileTimes[0].NormalizedValue == "2021-07-05T01:05:09Z" && fileTimes[0].ConfidenceHint == 0.05, "The modified time is a UTC timestamp candidate at confidence 0.05.");
    Require(fileTimes[1].Source == "filesystem:created" && fileTimes[1].NormalizedValue == "2021-07-06T08:00:00Z" && fileTimes[1].ConfidenceHint == 0.04, "The created time is a UTC timestamp candidate at confidence 0.04.");
    Require(fileTimes.All(field => field.NormalizedName == "timestamp" && field.SourceCategory == "filesystem" && field.FieldId.StartsWith($"{SampleEvidenceVersion}//filesystem:", StringComparison.Ordinal)), "File times are media-file timestamp candidates.");

    var early = Samples().Single(sample => sample.Name == "phone-jpeg") with { Created = "1979-12-31T23:59:59Z" };
    Require(!MapSample(early).Candidates.Any(field => field.Source == "filesystem:created"), "A created time before 1980 is a platform placeholder and gives no candidate.");
  }

  private static void ReadsFolderDatesAboveTheImportRoot()
  {
    var sample = Samples().Single(sample => sample.Name == "folder-time");
    var mapped = MapSample(sample);

    var lone = mapped.Candidates.Single(field => field.SourceCategory == "folder");
    Require(lone.Source == "folder:year_month_day_nested" && lone.NormalizedValue == "2007-08-03T00:00:00", "A day folder above the import root dates a lone file by its day; its leading number is no time.");
    Require(lone.SourceFile == "152300_img1234.png" && lone.ConfidenceHint == 0.2 && lone.FieldId == "3//folder:year_month_day_nested#0", "The folder candidate names the media file.");
    Require(!mapped.Candidates.Any(field => field.SourceCategory == "filename"), "The file name alone carries no date.");

    var row = DiscoveredRow(sample);
    var series = MetadataEvidenceMapper.Map(BuildDocument(sample), SampleEvidenceVersion, row, facts => PathTimes.Read(row.EvidencePath, facts, PathTimeTestLookup.SeriesOf(5)))
            .Candidates.Single(field => field.SourceCategory == "folder");
    Require(series.Source == "folder:year_month_day_nested+filename_time" && series.NormalizedValue == "2007-08-03T15:23:00", "A file of a series of times dates the file with the day and its time.");
    Require(series.ConfidenceHint == 0.25 && series.FieldId == "3//folder:year_month_day_nested+filename_time#0", "The folder candidate with a time has its own source and confidence.");
  }

  private static void GivesEveryCandidateAStableUniqueAddress()
  {
    foreach (var sample in Samples())
    {
      var first = MapSample(sample);
      var second = MapSample(sample);
      Require(first.Candidates.Select(field => field.FieldId).Distinct(StringComparer.Ordinal).Count() == first.Candidates.Count, $"Addresses of {sample.Name} must be unique.");
      Require(first.Candidates.Select(field => field.FieldId).SequenceEqual(second.Candidates.Select(field => field.FieldId)), $"Addresses of {sample.Name} must be equal for two builds.");
      Require(first.Candidates.Select(field => field.FieldIndex).SequenceEqual(Enumerable.Range(0, first.Candidates.Count)), $"Candidates of {sample.Name} are numbered in order.");
    }

    var keywords = MapSample(Samples().Single(sample => sample.Name == "sidecars")).Candidates.Where(field => field.Source == "XMP-dc:Subject").Select(field => field.FieldId);
    Require(keywords.SequenceEqual(new[] { "3/IMG_4521.JPG.xmp/XMP-dc:Subject#0", "3/IMG_4521.JPG.xmp/XMP-dc:Subject#1", "3/IMG_4521.JPG.xmp/XMP-dc:Subject#2" }), "List entries are positions 0 to n-1 of one source.");
    Require(new EvidenceAddress(3, string.Empty, "ExifIFD:DateTimeOriginal", 0).Format() == "3//ExifIFD:DateTimeOriginal#0", "An address formats as version/file/source#position.");
  }

  private static void KeepsLocalPathsOutOfTheStoredDocument()
  {
    foreach (var sample in Samples())
    {
      var document = BuildDocument(sample);
      var text = Encoding.UTF8.GetString(MetadataEvidenceBuilder.Serialize(document));
      var folder = Path.GetDirectoryName(sample.MediaPath)!;
      foreach (var form in new[] { folder, folder.Replace('\\', '/'), folder.Replace('/', '\\'), JsonSerializer.Serialize(folder).Trim('"') })
      {
        Require(!text.Contains(form, StringComparison.OrdinalIgnoreCase), $"The stored document of {sample.Name} must not contain its folder '{form}'.");
      }

      Require(!text.Contains("\"SourceFile\"", StringComparison.Ordinal) && !text.Contains("System:Directory", StringComparison.Ordinal) && !text.Contains("\"filename\"", StringComparison.Ordinal), $"Path keys of {sample.Name} are removed.");
      var roundTrip = MetadataEvidenceBuilder.Parse(text);
      var row = DiscoveredRow(sample);
      Require(
              DescribeMapping(MetadataEvidenceMapper.Map(roundTrip, SampleEvidenceVersion, row)).SequenceEqual(DescribeMapping(MetadataEvidenceMapper.Map(document, SampleEvidenceVersion, row))),
              $"Serialize then Parse of {sample.Name} must map to the same candidates.");
      Require(Encoding.UTF8.GetString(MetadataEvidenceBuilder.Serialize(roundTrip)) == text, $"The stored document of {sample.Name} must be stable across a round trip.");
    }

    var phone = BuildDocument(Samples().Single(sample => sample.Name == "phone-jpeg"));
    var phoneText = Encoding.UTF8.GetString(MetadataEvidenceBuilder.Serialize(phone));
    Require(phoneText.Contains("\"ExifIFD:ExposureTime\":0.008333333333", StringComparison.Ordinal), "Numbers keep their text.");
    Require(phoneText.StartsWith("{\"mapping\":10,\"tools\":{\"exiftool\":\"13.59\",\"ffprobe\":\"8.1.2\"},\"media\":{\"exiftool\":{\"ExifTool:ExifToolVersion\":13.59,", StringComparison.Ordinal), "The document starts with mapping, tools and media in tool key order.");
    Require(phone.Notes.Single().Message == "exiftool reported diagnostics while reading 'IMG_0412.JPG': Warning: [minor] Adjusted MakerNotes base" && phone.Notes.Single().File == "IMG_0412.JPG", "Notes keep the file name but not its folder.");
  }

  private static void KeepsTheFirstValueOfARepeatedKey()
  {
    var sample = new EvidenceSample(
            "repeated",
            Path.Combine(FileSystemRoot, "repeated", "a.jpg"),
            FileSystemRoot,
            "jpg",
            """{ "SourceFile": "a.jpg", "IFD0:Make": "Canon", "ExifIFD:ISO": 100, "IFD0:Make": "Nikon" }""",
            null,
            Array.Empty<SampleSidecar>(),
            null,
            Array.Empty<EvidenceNote>());

    var document = BuildDocument(sample);
    var text = Encoding.UTF8.GetString(MetadataEvidenceBuilder.Serialize(document));
    var mapped = MetadataEvidenceMapper.Map(document, 1, DiscoveredRow(sample));

    Require(text.Contains("\"IFD0:Make\":\"Canon\"", StringComparison.Ordinal) && !text.Contains("Nikon", StringComparison.Ordinal), "The stored output keeps the first value of a repeated key only.");
    Require(Candidate(mapped, "IFD0:Make").NormalizedValue == "Canon", "The mapping reads the first value.");
    var note = document.Notes.Single();
    Require(note.Type == "duplicate_output_key" && note.Source == "IFD0:Make" && note.File == "a.jpg", "A repeated key adds a note.");
  }

  /// <summary>
  /// exiftool -G1:4 keeps every occurrence of a repeated tag, naming the others Group:CopyN:Tag
  /// (N counts the tag name over the whole file). Evidence keeps them all; the mapping reads the
  /// occurrence without a copy number, or else the lowest one, under the plain Group:Tag source.
  /// The sample follows exiftool's output for the public Panasonic file P1020372.RW2, whose
  /// embedded JPEG repeats the main image's EXIF tags.
  /// </summary>
  private static void KeepsEveryCopyOfARepeatedTagAndMapsThePrimaryOne()
  {
    Require(ExiftoolKeys.WithoutCopy("IFD0:Copy2:Orientation", out var copy) == "IFD0:Orientation" && copy == 2, "A copy number is removed from the key.");
    Require(ExiftoolKeys.WithoutCopy("IFD0:Make", out copy) == "IFD0:Make" && copy == 0, "A key without a copy number stays as it is.");
    foreach (var key in new[] { "SourceFile", "XMP-dc:CopyrightNotice", "IFD0:Copy0:Make", "IFD0:CopyX:Make", "Copy1:Make" })
    {
      Require(ExiftoolKeys.WithoutCopy(key, out copy) == key && copy == 0, $"{key} has no copy number.");
    }

    var sample = new EvidenceSample(
            "copies",
            Path.Combine(FileSystemRoot, "raw", "P1020372.RW2"),
            FileSystemRoot,
            "rw2",
            """
            {
              "SourceFile": "C:/raw/P1020372.RW2",
              "System:FileName": "P1020372.RW2",
              "System:Copy1:FileName": "P1020372.RW2",
              "File:FileType": "RW2",
              "File:MIMEType": "image/x-panasonic-rw2",
              "IFD0:Make": "Panasonic",
              "IFD0:Model": "DMC-LX7",
              "IFD0:Orientation": 1,
              "File:Copy1:ImageWidth": 1920,
              "File:Copy1:ImageHeight": 1080,
              "IFD0:Copy1:Make": "Panasonic",
              "IFD0:Copy2:Orientation": 8,
              "ExifIFD:Copy1:ISO": 80,
              "ExifIFD:Copy1:DateTimeOriginal": "2023:11:18 09:49:12",
              "XMP-dc:Copy2:Title": "Later copy",
              "ExifIFD:ISO": 100,
              "ExifIFD:DateTimeOriginal": "2023:11:18 09:49:12",
              "XMP-dc:Copy1:Title": "First copy",
              "IFD1:Copy1:Orientation": 6,
              "ExifTool:Copy1:Warning": "[minor] Possibly incorrect maker notes offsets"
            }
            """,
            null,
            Array.Empty<SampleSidecar>(),
            null,
            Array.Empty<EvidenceNote>());

    var document = BuildDocument(sample);
    var text = Encoding.UTF8.GetString(MetadataEvidenceBuilder.Serialize(document));
    foreach (var key in new[] { "IFD0:Copy1:Make", "IFD0:Copy2:Orientation", "ExifIFD:Copy1:ISO", "XMP-dc:Copy2:Title", "IFD1:Copy1:Orientation" })
    {
      Require(text.Contains($"\"{key}\"", StringComparison.Ordinal), $"The stored evidence should keep the repeated tag {key}.");
    }

    Require(!text.Contains("FileName", StringComparison.Ordinal) && !document.Notes.Any(), "Path keys are removed with or without a copy number, and copies are no repeated keys.");
    var mapped = MetadataEvidenceMapper.Map(document, 1, DiscoveredRow(sample));
    Require(Candidate(mapped, "ExifIFD:ISO").NormalizedValue == "100" && Candidate(mapped, "ExifIFD:ISO").FieldId == "1//ExifIFD:ISO#0", "The occurrence without a copy number is the ISO candidate, under the plain source.");
    Require(Candidate(mapped, "File:ImageWidth").NormalizedValue == "1920" && Candidate(mapped, "File:ImageHeight").NormalizedValue == "1080", "A tag present only as a copy is still read.");
    Require(Candidate(mapped, "XMP-dc:Title").NormalizedValue == "First copy", "Among copies, the lowest copy number is read.");
    Require(Candidate(mapped, "IFD0:Orientation").NormalizedValue == "1" && !mapped.Candidates.Any(field => field.Source.StartsWith("IFD1:", StringComparison.Ordinal)), "IFD0 stays the orientation authority.");
    Require(mapped.Candidates.Count(field => field.Source == "IFD0:Make") == 1 && mapped.Candidates.All(field => !field.Source.Contains(":Copy", StringComparison.Ordinal)), "Each source is mapped once, never under a copy name.");
    Require(mapped.Warnings.Any(warning => warning.WarningType == "tool_reported_warning" && warning.Message.Contains("maker notes offsets", StringComparison.Ordinal)), "A tool warning that exiftool numbered is still reported.");
  }

  /// <summary>
  /// RAW files keep a preview in IFD0 and the full image in one of several SubIFDs; plain TIFF files
  /// keep the full image in IFD0. The sizes follow exiftool's output for public raw samples.
  /// </summary>
  private static void TakesTheTiffMainImageFromTheLargestOfIfd0AndTheSubIfds()
  {
    // Kodak DCR: two 380 px previews, the full image in SubIFD1 and a 760 px preview in SubIFD2.
    var dcr = MainImageCandidates("""
            { "IFD0:SubfileType": 1, "IFD0:ImageWidth": 380, "IFD0:ImageHeight": 252,
              "SubIFD:ImageWidth": 380, "SubIFD:ImageHeight": 252,
              "SubIFD1:SubfileType": 0, "SubIFD1:ImageWidth": 3040, "SubIFD1:ImageHeight": 2016,
              "SubIFD2:ImageWidth": 760, "SubIFD2:ImageHeight": 504 }
            """);
    Require(dcr == "SubIFD:ImageWidth=3040 SubIFD:ImageHeight=2016", $"The largest SubIFD image is the only size candidate; got {dcr}.");

    // Nikon NEF without an IFD0 size: the full image in SubIFD1, empty sizes in SubIFD4.
    var nef = MainImageCandidates("""
            { "IFD0:SubfileType": 1, "SubIFD1:ImageWidth": 4000, "SubIFD1:ImageHeight": 2672,
              "SubIFD3:ImageWidth": 448, "SubIFD3:ImageHeight": 276, "SubIFD4:ImageWidth": 0, "SubIFD4:ImageHeight": 0 }
            """);
    Require(nef == "SubIFD:ImageWidth=4000 SubIFD:ImageHeight=2672", $"A SubIFD image is a candidate without an IFD0 size; got {nef}.");

    // A TIFF with a small SubIFD thumbnail, and a DNG whose IFD0 preview is as large as its raw image.
    var tiff = MainImageCandidates("""
            { "IFD0:ImageWidth": 2400, "IFD0:ImageHeight": 1600, "SubIFD:ImageWidth": 240, "SubIFD:ImageHeight": 160 }
            """);
    Require(tiff == "IFD0:ImageWidth=2400 IFD0:ImageHeight=1600", $"A larger IFD0 image stays the size candidate; got {tiff}.");
    var tie = MainImageCandidates("""
            { "IFD0:ImageWidth": 4032, "IFD0:ImageHeight": 3024, "SubIFD:ImageWidth": 4032, "SubIFD:ImageHeight": 3024 }
            """);
    Require(tie == "IFD0:ImageWidth=4032 IFD0:ImageHeight=3024", $"IFD0 wins a tie; got {tie}.");
    Require(MainImageCandidates("""{ "SubIFD:ImageWidth": 4000, "SubIFD1:ImageHeight": 3000 }""") == string.Empty, "A width and a height of different SubIFDs are no image.");

    var resolved = new MetadataResolutionEngine().Resolve(
            MapExiftoolOutput("a.dng", """{ "IFD0:ImageWidth": 256, "IFD0:ImageHeight": 171, "SubIFD2:ImageWidth": 5760, "SubIFD2:ImageHeight": 3840 }""").Candidates,
            DefaultResolutionRules.All);
    Require(
            resolved.Decisions["dimensions"].Value == "5760x3840" && resolved.Decisions["width"].SelectedBy == "rule:width:exif:SubIFD:ImageWidth" && !resolved.Decisions["width"].HadConflicts,
            "A RAW file resolves the SubIFD size by rule, without a conflict with its IFD0 preview.");
  }

  private static string MainImageCandidates(string exiftool) =>
          string.Join(' ', MapExiftoolOutput("a.dng", exiftool).Candidates
                  .Where(field => field.NormalizedName is "image_width" or "image_height")
                  .Select(field => $"{field.Source}={field.NormalizedValue}"));

  private static void SuppressesRedundantOsxPhotosSidecarTimestampsAndDemotesStandaloneOsxPhotosXmp()
  {
    var osxphotosPayload = """{"schema":"osxphotos-runner/full-sidecar/v1","uuid":"11111111-1111-1111-1111-111111111111","date":"2023-05-01T10:00:00+02:00","date_original":"2023-05-01T10:00:00+02:00","keywords":["family"]}""";
    var osxphotosXmp = """{"XMP-x:XMPToolkit":"osxphotos","XMP-exif:DateTimeOriginal":"2023:05:01 10:00:00","XMP-photoshop:DateCreated":"2023:05:01 10:00:00","XMP-xmp:ModifyDate":"2023:05:02 10:00:00","XMP-dc:Subject":["family","AppleLabel"],"XMP-dc:Title":"From osxphotos XMP"}""";
    var lightroomXmp = """{"XMP-x:XMPToolkit":"Adobe XMP Core 6.0.0","XMP-exif:DateTimeOriginal":"2018:07:12 09:30:00","XMP-dc:Subject":["lr-tag"]}""";
    var exiftoolListing = """{"EXIF:DateTimeOriginal":"2023:05:01 10:00:00","XMP:Subject":["AppleLabel"],"XMP:Title":"From ExifTool JSON"}""";

    // With .osxphotos.json present: suppress redundant timestamps from osxphotos XMP and exiftool_json,
    // while keeping genuine third-party (Lightroom/Adobe) XMP timestamps and non-redundant titles.
    var combinedSample = new EvidenceSample(
        "osxphotos-dedup",
        Path.Combine(PictureFolder, "20190615_143200.jpg"),
        PictureFolder,
        "jpg",
        null,
        null,
        new[]
        {
          new SampleSidecar("20190615_143200.jpg.osxphotos.json", MetadataSidecarDetector.OsxPhotosSidecarType, SidecarForm.FullFilename, "read", "osxphotos_parser", osxphotosPayload),
          new SampleSidecar("20190615_143200.jpg.xmp", MetadataSidecarDetector.XmpSidecarType, SidecarForm.FullFilename, "read", "exiftool", osxphotosXmp),
          new SampleSidecar("20190615_143200.xmp", MetadataSidecarDetector.XmpSidecarType, SidecarForm.SameStem, "read", "exiftool", lightroomXmp),
          new SampleSidecar("20190615_143200.jpg.json", MetadataSidecarDetector.ExiftoolJsonSidecarType, SidecarForm.FullFilename, "read", "exiftool_json_parser", exiftoolListing),
        },
        null,
        Array.Empty<EvidenceNote>());
    var combined = MapSample(combinedSample);
    Require(combined.Candidates.Any(field => field.Source == "osxphotos:date"), "The osxphotos record keeps its own timestamp.");
    Require(!combined.Candidates.Any(field => field.SourceFile == "20190615_143200.jpg.xmp" && field.NormalizedName == "timestamp"), "Sibling osxphotos XMP timestamps are suppressed when .osxphotos.json was read.");
    Require(!combined.Candidates.Any(field => field.SourceCategory == "exiftool_json" && field.NormalizedName == "timestamp"), "Sibling exiftool_json timestamps are suppressed when .osxphotos.json was read.");
    Require(combined.Candidates.Any(field => field.SourceFile == "20190615_143200.jpg.xmp" && field.NormalizedName == "title"), "Non-redundant fields from sibling osxphotos XMP remain available.");
    Require(combined.Candidates.Any(field => field.SourceFile == "20190615_143200.jpg.json" && field.NormalizedName == "title"), "Non-redundant fields from sibling exiftool_json remain available.");
    Require(combined.Candidates.Any(field => field.SourceFile == "20190615_143200.xmp" && field.NormalizedName == "timestamp" && field.SourceCategory == "xmp_sidecar" && field.NormalizedValue == "2018-07-12T09:30:00"), "Third-party XMP sidecars (XMPToolkit != osxphotos) preserve their timestamps.");

    // Standalone osxphotos XMP (no .osxphotos.json): capture timestamps are tagged under osxphotos
    // so filename dates outrank them instead of losing to xmp_sidecar priority.
    var standaloneSample = new EvidenceSample(
        "osxphotos-standalone-xmp",
        Path.Combine(PictureFolder, "20190615_143200.jpg"),
        PictureFolder,
        "jpg",
        null,
        null,
        new[]
        {
          new SampleSidecar("20190615_143200.jpg.xmp", MetadataSidecarDetector.XmpSidecarType, SidecarForm.FullFilename, "read", "exiftool", osxphotosXmp),
        },
        null,
        Array.Empty<EvidenceNote>());
    var standalone = MapSample(standaloneSample);
    Require(standalone.Candidates.Any(field => field.SourceCategory == "osxphotos" && field.Source == "osxphotos:XMP-exif:DateTimeOriginal"), "Standalone osxphotos XMP capture timestamps carry category osxphotos.");
    Require(standalone.Candidates.Any(field => field.SourceCategory == "xmp_sidecar" && field.Source == "XMP-xmp:ModifyDate"), "ModifyDate in a standalone osxphotos XMP stays at modify-date priority.");
    var resolvedStandalone = new MetadataResolutionEngine(() => DateTimeOffset.Parse("2026-11-02T12:00:00Z")).Resolve(standalone.Candidates, DefaultResolutionRules.All).Decisions["captured_at"];
    Require(resolvedStandalone.SelectedBy == "rule:captured_at:filename:*" && resolvedStandalone.Value == "2019-06-15T14:32:00", $"Filename date must outrank standalone osxphotos XMP timestamp; got {resolvedStandalone.SelectedBy} ({resolvedStandalone.Value}).");

    // Without a filename date, standalone osxphotos XMP still beats folder and filesystem dates.
    var folderOnlySample = new EvidenceSample(
        "osxphotos-standalone-folder",
        Path.Combine(PictureFolder, "IMG_0001.JPG"),
        PictureFolder,
        "jpg",
        null,
        null,
        new[]
        {
          new SampleSidecar("IMG_0001.JPG.xmp", MetadataSidecarDetector.XmpSidecarType, SidecarForm.FullFilename, "read", "exiftool", osxphotosXmp),
        },
        null,
        Array.Empty<EvidenceNote>());
    var resolvedFolder = new MetadataResolutionEngine(() => DateTimeOffset.Parse("2026-11-02T12:00:00Z")).Resolve(MapSample(folderOnlySample).Candidates, DefaultResolutionRules.All).Decisions["captured_at"];
    Require(resolvedFolder.SelectedBy == "rule:captured_at:osxphotos:*" && resolvedFolder.SelectedCandidate?.Source == "osxphotos:XMP-photoshop:DateCreated", $"Standalone osxphotos XMP should beat folder and filesystem dates; got {resolvedFolder.SelectedBy} ({resolvedFolder.SelectedCandidate?.Source}).");
  }

  private static void CatalogsEveryRowAndParserSource()
  {
    var catalog = MetadataEvidenceMapper.SourceCatalog;
    Require(catalog.All(entry => entry.Field.Length > 0 && entry.Category.Length > 0 && entry.Source.Length > 0), "Every catalog entry names a field, a category and a source.");
    Require(catalog.Distinct().Count() == catalog.Count, "Catalog entries are unique.");
    var entries = catalog.ToHashSet();
    foreach (var (field, category, source) in new[]
    {
      ("timestamp", "matroska", "Matroska:DateTimeOriginal"),
      ("timestamp", "asf", "ASF:CreationDate"),
      ("camera_make", "quicktime", "UserData:Make"),
      ("lens_model", "makernotes", "Canon:LensModel"),
      ("timestamp", "xmp_sidecar", "XMP-exif:DateTimeOriginal"),
      ("altitude", "xmp_sidecar", "Composite:GPSAltitude"),
      ("rating", "xmp_sidecar", "XMP-xmp:Rating"),
      ("keywords", "iptc", "IPTC:Keywords"),
      ("timestamp", "iptc", "IPTC:DateCreated"),
      ("timestamp", "flashpix", "FlashPix:CreateDate"),
      ("timestamp", "xmp_sidecar", "XMP-exif:DateTimeDigitized"),
      ("timestamp", "composite", "Composite:GPSDateTime"),
      ("timestamp", "filesystem", "filesystem:modified"),
      ("timestamp", "filesystem", "filesystem:created"),
      ("timestamp", "apple_aae", "apple_aae:capturedate"),
    })
    {
      Require(entries.Contains(new CatalogSource(field, category, source)), $"The catalog should list {field} {category} {source}.");
    }

    // Every candidate the samples produce is in the catalog.
    foreach (var candidate in Samples().SelectMany(sample => MapSample(sample).Candidates))
    {
      Require(entries.Contains(new CatalogSource(candidate.NormalizedName, candidate.SourceCategory, candidate.Source)), $"{candidate.NormalizedName} {candidate.SourceCategory} {candidate.Source} is produced but not catalogued.");
    }

    // Every concrete file-name and folder source is produced by some path, and every one it produces is catalogued.
    var examples = new List<(string FilePath, string? Make, string? Sidecar)>();
    foreach (var example in PathDateTests.NameExamples.Where(example => example.Moment is not null))
    {
      examples.Add((Path.Combine(FileSystemRoot, "photos", example.Path.Replace('/', Path.DirectorySeparatorChar)), example.Make, example.Sidecar));
    }

    examples.Add((Path.Combine(FileSystemRoot, "photos", "2015-January-30_16-00-00.777_4000x3000_IMG_1234.JPG"), null, null));
    examples.Add((Path.Combine(FileSystemRoot, "photos", "2015-January-30_19-12-21.000_4000x3000_20130601_140322.jpg"), null, null));
    var fileNameFields = examples.SelectMany(example => FilenameDateParser.Parse(example.FilePath, example.Make, example.Sidecar is null ? Array.Empty<string>() : new[] { example.Sidecar })).ToArray();
    var library = Path.Combine(FileSystemRoot, "library");
    var folderPaths = new[]
    {
      "2019/06/15/101500_IMG.jpg", "2019-06-15/10-15-00 IMG.jpg", "2019-06-15 Trip/101500.jpg", "20190615/101500.jpg", "06152019/101500.jpg",
      "15 Jun 2019/101500.jpg", "15.06.2019/101500.jpg", "19/06/15/101500.jpg", "Lib/Masters/2019/06/15/20190615-101530/IMG.jpg", "Lib/Masters/2009/Roll 1/IMG.jpg",
      "April 2019/IMG.jpg", "2019-06/IMG.jpg", "2019/06/IMG.jpg", "2019/IMG.jpg", "Model 2019/IMG.jpg",
      "2019/06/15/IMG.jpg", "2019-06-15/IMG.jpg", "2019-06-15 Trip/IMG.jpg", "20190615/IMG.jpg", "06152019/256100.jpg", "15 Jun 2019/IMG.jpg", "15.06.2019/IMG.jpg", "19/06/15/IMG.jpg",
    }.Select(path => Path.Combine(library, path.Replace('/', Path.DirectorySeparatorChar)));
    var folderFields = folderPaths.SelectMany(path => FolderDateParser.Parse(path, fileNameTimeTrusted: true)).ToArray();
    foreach (var field in fileNameFields.Concat(folderFields))
    {
      Require(entries.Contains(new CatalogSource(field.NormalizedName, field.SourceCategory, field.Source)), $"{field.NormalizedName} {field.SourceCategory} {field.Source} is produced but not catalogued.");
    }

    var produced = fileNameFields.Concat(folderFields).Select(field => field.Source).ToHashSet(StringComparer.Ordinal);
    var bases = FilenameDateParser.Sources.Concat(FolderDateParser.Sources).Select(entry => entry.Source)
        .Where(source => !source.StartsWith(FilenameDateParser.EmbeddedPrefix, StringComparison.Ordinal) || source == "filename:embedded_compact_datetime");
    Require(bases.All(produced.Contains), $"Every file-name and folder source is produced by some path; missing {string.Join(", ", bases.Where(source => !produced.Contains(source)))}.");
    Require(catalog.Where(entry => entry.Category is "filename" or "folder").All(entry => NameDatePrecision.ForSource(entry.Source) is not null), "Every catalogued path source has a precision.");
    Require(catalog.Count(entry => entry.Category == "takeout") == TakeoutJsonParser.Sources.Count && catalog.Count(entry => entry.Category == "apple_plist") == 8, "The Takeout and Apple sources are catalogued.");
  }

  private static void PinsTheMappingOutputOfAllSamples()
  {
    var lines = Samples().SelectMany(sample => DescribeMapping(MapSample(sample)).Prepend($"sample {sample.Name}"));
    var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", lines)))).ToLowerInvariant();
    Require(MetadataEvidenceMapper.Version == 10 && hash == MappingOutputSha256, $"Mapping version {MetadataEvidenceMapper.Version} output changed: SHA-256 {hash}.");
  }

  private static IEnumerable<string> DescribeMapping(MappedEvidence mapped)
  {
    foreach (var field in mapped.Candidates)
    {
      yield return string.Join('|', "candidate", field.FieldId, field.NormalizedName, field.NormalizedValue ?? "(null)", field.ValueType, field.RawValue, field.Source, field.SourceCategory, field.ExtractedByAdapter, field.SourceFile, field.ConfidenceHint?.ToString("R", CultureInfo.InvariantCulture) ?? "(null)", field.RecordRelationship, field.FieldIndex.ToString(CultureInfo.InvariantCulture));
    }

    foreach (var warning in mapped.Warnings)
    {
      yield return string.Join('|', "warning", warning.WarningType, warning.Severity, warning.Message, warning.Source, warning.SourceCategory, warning.ExtractedByAdapter, warning.SourceFile, warning.ContextJson ?? "(null)");
    }

    foreach (var row in mapped.TechnicalProfile)
    {
      yield return string.Join('|', "profile", row.PropertyName, row.PropertyValue ?? "(null)", row.ValueType, row.RawValue, row.Source, row.SourceCategory, row.ExtractedByAdapter, row.SourceFile, row.ConfidenceHint?.ToString("R", CultureInfo.InvariantCulture) ?? "(null)", row.EvidenceRelationship);
    }

    foreach (var sidecar in mapped.Sidecars)
    {
      yield return string.Join('|', "sidecar", sidecar.SidecarPath, sidecar.SidecarType, sidecar.SourceCategory, sidecar.DetectedByAdapter, sidecar.Relationship, sidecar.Status);
    }
  }

  private static IReadOnlyList<EvidenceSample> Samples()
  {
    var phonePath = Path.Combine(PictureFolder, "IMG_0412.JPG");
    var none = Array.Empty<SampleSidecar>();
    var noNotes = Array.Empty<EvidenceNote>();
    return new[]
    {
      new EvidenceSample("phone-jpeg", phonePath, PictureFolder, "jpg", PhoneJpegExiftool, null, none, "2021-07-06T08:00:00Z", new[]
      {
        new EvidenceNote("tool_stderr_output", "warning", $"exiftool reported diagnostics while reading '{phonePath}': Warning: [minor] Adjusted MakerNotes base", "exiftool", "tool", "exiftool", phonePath),
      }),
      new EvidenceSample("heic", Path.Combine(PictureFolder, "IMG_2208.HEIC"), PictureFolder, "heic", PhoneHeicExiftool, null, none, null, noNotes),
      new EvidenceSample("nef", Path.Combine(FileSystemRoot, "raw", "D2H_3957.NEF"), FileSystemRoot, "nef", NefExiftool, null, none, null, noNotes),
      new EvidenceSample("crw", Path.Combine(FileSystemRoot, "raw", "CRW_1693.CRW"), FileSystemRoot, "crw", CrwExiftool, null, none, null, noNotes),
      new EvidenceSample("tiff-scan", Path.Combine(FileSystemRoot, "scans", "1998", "summer cabin.tif"), FileSystemRoot, "tif", ScanTiffExiftool, null, none, null, noNotes),
      new EvidenceSample("iphone-mov", Path.Combine(PictureFolder, "IMG_0413.MOV"), PictureFolder, "mov", PhoneMovExiftool, PhoneMovFfprobe, none, null, noNotes),
      new EvidenceSample("avi", Path.Combine(FileSystemRoot, "video", "brush_hair_0.avi"), FileSystemRoot, "avi", AviExiftool, AviFfprobe, none, null, noNotes),
      new EvidenceSample("sidecars", Path.Combine(TakeoutFolder, "IMG_4521.JPG"), TakeoutFolder, "jpg", SidecarMediaJpegExiftool, null, new[]
      {
        new SampleSidecar("IMG_4521.xmp", "xmp", SidecarForm.SameStem, "read", "exiftool", SameStemXmpExiftool),
        new SampleSidecar("IMG_4521.JPG.xmp", "xmp", SidecarForm.FullFilename, "read", "exiftool", FullFormXmpExiftool),
        new SampleSidecar("IMG_4521.json", "takeout_json", SidecarForm.SameStem, "warning", null, null),
        new SampleSidecar("IMG_4521.JPG.json", "takeout_json", SidecarForm.FullFilename, "read", "takeout_parser", TakeoutJson),
        new SampleSidecar("IMG_4521.plist", "apple_plist", SidecarForm.SameStem, "read", "plist_parser", ApplePlistXml),
      }, null, new[]
      {
        new EvidenceNote("sidecar_signature_mismatch", "warning", $"Adjacent JSON file '{Path.Combine(TakeoutFolder, "IMG_4521.json")}' lacks a Google Takeout schema signature and contributes no fields.", "takeout_json", "sidecar", "sidecar_detector", Path.Combine(TakeoutFolder, "IMG_4521.json")),
      }),
      // The import root is the day folder itself: the folders above it still date the file.
      new EvidenceSample("folder-time", Path.Combine(DayFolder, "152300_img1234.png"), DayFolder, "png", FolderTimePngExiftool, null, none, null, noNotes),
      new EvidenceSample("iptc-jpeg", Path.Combine(FileSystemRoot, "photos", "000000404249.jpg"), FileSystemRoot, "jpg", IptcJpegExiftool, null, none, null, noNotes),
      new EvidenceSample("fpx", Path.Combine(FileSystemRoot, "photos", "input_truecolor.fpx"), FileSystemRoot, "fpx", FlashPixExiftool, null, none, null, noNotes),
    };
  }

  private static MetadataEvidenceDocument BuildDocument(EvidenceSample sample)
  {
    var folder = Path.GetDirectoryName(sample.MediaPath)!;
    var sidecars = sample.Sidecars
            .Select(sidecar => new CapturedSidecar(
                    new DetectedSidecarCandidate(Path.Combine(folder, sidecar.FileName), sidecar.Type, sidecar.Form),
                    sidecar.Status,
                    sidecar.Reader,
                    sidecar.Payload is null
                            ? null
                            : sidecar.Type is "apple_plist" or "apple_aae"
                                    ? ApplePlistParser.ToPayload(ApplePlistParser.ReadEntries(sidecar.FileName, sidecar.Payload).Entries)
                                    : Json(sidecar.Payload)))
            .ToArray();
    return MetadataEvidenceBuilder.Build(
            sample.MediaPath,
            SampleTools,
            sample.Exiftool is null ? null : Json(sample.Exiftool),
            sample.Ffprobe is null ? null : Json(sample.Ffprobe),
            sidecars,
            sample.Created,
            sample.Notes);
  }

  /// <summary>Maps the exiftool output of one image without sidecar files, as the evidence mapping reads it.</summary>
  private static MappedEvidence MapExiftoolOutput(string fileName, string exiftool)
  {
    var folder = Path.Combine(FileSystemRoot, "photos");
    var format = Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();
    var sample = new EvidenceSample(fileName, Path.Combine(folder, fileName), folder, format.Length == 0 ? "jpg" : format, exiftool, null, Array.Empty<SampleSidecar>(), null, Array.Empty<EvidenceNote>());
    return MapSample(sample);
  }

  private static MappedEvidence MapSample(EvidenceSample sample) =>
          MetadataEvidenceMapper.Map(BuildDocument(sample), SampleEvidenceVersion, DiscoveredRow(sample));

  private static DiscoveredFileRow DiscoveredRow(EvidenceSample sample) =>
          new(
                  $"file-{sample.Name}",
                  "job-1",
                  null,
                  $"file_copy_{sample.Name}",
                  $"file_copy_revision_{sample.Name}",
                  $"minnex_item_{sample.Name}",
                  "new",
                  sample.MediaPath,
                  Path.GetRelativePath(sample.SourceFolderRoot, sample.MediaPath).Replace('\\', '/'),
                  sample.SourceFolderRoot,
                  2_048_576,
                  SampleModifiedTime,
                  sample.FileFormat,
                  "2024-03-01T00:00:00.000Z",
                  sample.MediaPath,
                  FileCopyRevisions.Active,
                  $"file_copy_revision_{sample.Name}");

  private static RawMetadataFieldRow Candidate(MappedEvidence mapped, string source) =>
          mapped.Candidates.SingleOrDefault(field => field.Source == source)
          ?? throw new InvalidOperationException($"Expected one candidate from {source}; got: {string.Join(", ", mapped.Candidates.Select(field => field.Source))}.");

  private static JsonElement Json(string text)
  {
    using var document = JsonDocument.Parse(text);
    return document.RootElement.Clone();
  }

  private static string? NormalizeWarning(string valueType, string jsonValue)
  {
    using var document = JsonDocument.Parse(jsonValue);
    var rawValue = document.RootElement.ValueKind == JsonValueKind.String ? document.RootElement.GetString()! : document.RootElement.GetRawText();
    return MetadataValueNormalization.Normalize(valueType, document.RootElement, rawValue).WarningType;
  }
}
