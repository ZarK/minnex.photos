using System.Reflection;
using System.Text.Json;
using Minnex.Photos.Sidecar;

internal static class MetadataResolutionEngineTests
{
  private static readonly DateTimeOffset TestNow = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

  public static void Run(string repoRoot)
  {
    GroupsCandidatesByCanonicalFieldForOneFile();
    RejectsInvalidCandidateFamilies();
    UsesRulesInPriorityOrderAndSupportsWildcards();
    FallsBackToConfidenceOnlyWhenNoRuleMatches();
    ReturnsNullWhenEveryCandidateIsInvalid();
    DetectsTimestampAndGpsConflicts();
    FileTimesModifyDatesAndGpsTimesNeverMakeACaptureDateConflict();
    NewlyMappedDatesRankBetweenCaptureDatesAndFileTimes();
    ACaptureDayTakesTheTimeOfACaptureDateOnTheSameDay();
    DaysAndClockTimesConflictOnlyBeyondADay();
    DurationsConflictOnlyBeyondTheTolerance();
    PairsDimensionsAndCoordinatesBySource();
    VideoDimensionsComeFromTheDecodedStream();
    CameraSettingsResolveByRuleAndNeverConflict();
    KeywordsKeepEveryKeywordOfTheWinningSource();
    EvaluatesCandidatesWithPrecisionValidityPriorityAndConflictStatus();
    KeepsResolutionInputPerFileByApiContract();
    ComparesFixtureBackedCorpusSelections(repoRoot);
  }

  private static void GroupsCandidatesByCanonicalFieldForOneFile()
  {
    var result = Engine().Resolve(new[]
    {
      Field("timestamp", "2024-01-02T03:04:05Z", "EXIF:DateTimeOriginal", "exif"),
      Field("image_width", "4000", "File:ImageWidth", "file"),
      Field("image_height", "3000", "File:ImageHeight", "file"),
      Field("camera_make", "Canon", "EXIF:Make", "exif"),
      Field("unrelated", "not selected", "File:Comment", "file"),
    }, new[]
    {
      Rule("captured_at", 0, "exif", "EXIF:DateTimeOriginal"),
      Rule("width", 0, "file", "File:ImageWidth"),
      Rule("height", 0, "file", "File:ImageHeight"),
      Rule("camera_make", 0, "exif", "EXIF:Make"),
    });

    Require(result.Decisions["captured_at"].Value == "2024-01-02T03:04:05Z", "Timestamp candidates should map to captured_at.");
    Require(result.Decisions["width"].Value == "4000" && result.Decisions["height"].Value == "3000", $"Image dimensions should map to independent width and height fields. Got {result.Decisions["width"].Value ?? "null"}/{result.Decisions["height"].Value ?? "null"}.");
    Require(result.Decisions["dimensions"].Value == "4000x3000" && result.Decisions["dimensions"].SelectedBy == "derived:dimensions", "Validated width and height should produce a derived dimensions decision.");
    Require(result.Decisions["camera_make"].SelectedBy == "rule:camera_make:exif:EXIF:Make", "Rule decisions should retain inspectable field, category, and pattern text.");
  }

  private static void RejectsInvalidCandidateFamilies()
  {
    var rules = new[]
    {
      Rule("captured_at", 0, "exif", "*"), Rule("latitude", 0, "exif", "*"), Rule("longitude", 0, "exif", "*"),
      Rule("title", 0, "xmp", "*"), Rule("width", 0, "file", "*"), Rule("height", 0, "file", "*"),
    };
    var result = Engine().Resolve(new[]
    {
      Field("timestamp", "1970-01-01T00:00:00Z", "EXIF:DateTimeOriginal", "exif"),
      Field("timestamp", "2001-01-01T00:00:00Z", "EXIF:CreateDate", "exif"),
      Field("timestamp", "2040-01-01T00:00:00Z", "XMP:CreateDate", "exif"),
      Field("timestamp", null, "EXIF:ModifyDate", "exif"),
      Field("latitude", "0", "EXIF:GPSLatitude", "exif"),
      Field("longitude", "0", "EXIF:GPSLongitude", "exif"),
      Field("title", " \t ", "XMP:Title", "xmp"),
      Field("title", "<none>", "XMP:Title", "xmp"),
      Field("title", "\u0001\u0002", "XMP:Title", "xmp"),
      Field("image_width", "0", "File:ImageWidth", "file"),
      Field("image_height", "100", "File:ImageHeight", "file"),
    }, rules);

    Require(result.Decisions["captured_at"].SelectedBy == "no_valid_candidates", "Epoch, firmware defaults, malformed, and far-future timestamps should be rejected.");
    Require(result.Decisions["latitude"].SelectedBy == "no_valid_candidates" && result.Decisions["longitude"].SelectedBy == "no_valid_candidates", "Null Island GPS pairs should be rejected together.");
    Require(result.Decisions["title"].SelectedBy == "no_valid_candidates", "Whitespace, sentinels, and control-only strings should be rejected.");
    Require(result.Decisions["width"].SelectedBy == "no_valid_candidates" && result.Decisions["height"].SelectedBy == "no_valid_candidates", "Zero dimensions should reject the complete dimension pair.");

    var unpaired = Engine().Resolve(new[] { Field("latitude", "59.91", "EXIF:GPSLatitude", "exif") }, rules);
    Require(unpaired.Decisions["latitude"].SelectedBy == "no_valid_candidates", "Unpaired coordinates should be rejected.");
    var extreme = Engine().Resolve(new[]
    {
      Field("image_width", "100000", "File:ImageWidth", "file"), Field("image_height", "1", "File:ImageHeight", "file"),
    }, rules);
    Require(extreme.Decisions["width"].SelectedBy == "no_valid_candidates", "Implausible aspect ratios should be rejected.");
  }

  private static void UsesRulesInPriorityOrderAndSupportsWildcards()
  {
    var result = Engine().Resolve(new[]
    {
      Field("timestamp", "2024-01-01T10:00:00Z", "filename:compact_datetime", "filename", confidence: 0.99),
      Field("timestamp", "2024-01-02T10:00:00Z", "EXIF:DateTimeOriginal", "exif", confidence: 0.2),
    }, new[]
    {
      Rule("captured_at", 0, "exif", "EXIF:DateTimeOriginal"), Rule("captured_at", 1, "filename", "*"),
    });
    Require(result.Decisions["captured_at"].Value == "2024-01-02T10:00:00Z", "A lower-confidence exact rule match should win before later rules.");
    Require(result.Decisions["captured_at"].SelectedBy == "rule:captured_at:exif:EXIF:DateTimeOriginal", "Exact rule decisions should use the corpus-compatible rule form.");

    var fallThrough = Engine().Resolve(new[]
    {
      Field("timestamp", "2000-01-01T10:00:00Z", "EXIF:DateTimeOriginal", "exif"),
      Field("timestamp", "2024-01-03T10:00:00Z", "filename:compact_datetime", "filename"),
    }, new[] { Rule("captured_at", 0, "exif", "*"), Rule("captured_at", 1, "filename", "*") });
    Require(fallThrough.Decisions["captured_at"].Value == "2024-01-03T10:00:00Z", "An invalid high-priority candidate should fall through to a valid lower-priority source.");
  }

  private static void FallsBackToConfidenceOnlyWhenNoRuleMatches()
  {
    var result = Engine().Resolve(new[]
    {
      Field("title", "Lower confidence", "custom:title", "custom", confidence: 0.1),
      Field("title", "Higher confidence", "custom:label", "custom", confidence: 0.9),
    }, new[] { Rule("title", 0, "xmp", "*") });
    var decision = result.Decisions["title"];
    Require(decision.Value == "Higher confidence" && decision.SelectedBy == "confidence_fallback", "Confidence fallback should choose the strongest valid candidate only when no rule matches.");
    Require(decision.Warnings.Any(warning => warning.WarningType == "confidence_fallback" && warning.Severity == "info"), "Confidence fallback should emit an info warning.");
  }

  private static void ReturnsNullWhenEveryCandidateIsInvalid()
  {
    var result = Engine().Resolve(new[] { Field("description", "Unknown", "XMP:Description", "xmp") }, new[] { Rule("description", 0, "xmp", "*") });
    var decision = result.Decisions["description"];
    Require(decision.Value is null && decision.SelectedBy == "no_valid_candidates", "All-invalid fields should resolve to null with a stable selection reason.");
    Require(decision.Warnings.Single().WarningType == "all_candidates_invalid", "All-invalid fields should retain useful warning detail.");
  }

  private static void DetectsTimestampAndGpsConflicts()
  {
    var rules = new[] { Rule("captured_at", 0, "exif", "*"), Rule("captured_at", 1, "xmp", "*") };
    var conflict = Engine().Resolve(new[]
    {
      Field("timestamp", "2024-01-01T10:00:00Z", "EXIF:DateTimeOriginal", "exif"),
      Field("timestamp", "2024-01-06T10:00:00Z", "XMP:CreateDate", "xmp"),
    }, rules);
    Require(conflict.Decisions["captured_at"].HadConflicts, "A five-day timestamp difference should warn.");

    var equivalent = Engine().Resolve(new[]
    {
      Field("timestamp", "2024-01-01T12:00:00+02:00", "EXIF:DateTimeOriginal", "exif"),
      Field("timestamp", "2024-01-01T10:00:00Z", "XMP:CreateDate", "xmp"),
    }, rules);
    Require(!equivalent.Decisions["captured_at"].HadConflicts, "Timezone-equivalent timestamps should not warn.");

    var points = new[]
    {
      Field("latitude", "59.9127", "EXIF:GPSLatitude", "exif", sourceFile: "one.jpg"),
      Field("longitude", "10.7461", "EXIF:GPSLongitude", "exif", sourceFile: "one.jpg"),
      Field("latitude", "60.0000", "XMP:GPSLatitude", "xmp", sourceFile: "one.xmp"),
      Field("longitude", "11.0000", "XMP:GPSLongitude", "xmp", sourceFile: "one.xmp"),
    };
    Require(MetadataResolutionEngine.HasGpsConflict(points), "Meaningfully different valid GPS pairs should warn.");
    var gpsResolution = Engine().Resolve(points, new[] { Rule("latitude", 0, "exif", "*"), Rule("longitude", 0, "exif", "*") });
    Require(gpsResolution.Decisions["latitude"].HadConflicts && gpsResolution.Decisions["longitude"].HadConflicts, "GPS conflicts should be recorded on both coordinate decisions.");
  }

  /// <summary>
  /// A copy's file times and the dates a program last saved the file disagree with the capture date
  /// on most photos, and a camera can keep a GPS time from a stale fix, so they never make a
  /// capture-date conflict; two embedded capture dates days apart still do.
  /// </summary>
  private static void FileTimesModifyDatesAndGpsTimesNeverMakeACaptureDateConflict()
  {
    var laterTimes = new[]
    {
      Field("timestamp", "2024-03-01T08:00:00Z", "filesystem:modified", "filesystem"),
      Field("timestamp", "2025-01-01T09:00:00Z", "filesystem:created", "filesystem"),
      Field("timestamp", "2021-05-05T10:00:00", "IFD0:ModifyDate", "exif"),
      Field("timestamp", "2022-07-07T11:00:00", "XMP-xmp:ModifyDate", "xmp"),
      Field("timestamp", "2019-04-02T09:12:40Z", "Composite:GPSDateTime", "composite"),
    };
    var single = Engine().Resolve(laterTimes.Prepend(Field("timestamp", "2019-06-15T14:32:00", "ExifIFD:DateTimeOriginal", "exif")).ToArray(), DefaultResolutionRules.All);
    Require(
            single.Decisions["captured_at"].Value == "2019-06-15T14:32:00" && !single.Decisions["captured_at"].HadConflicts,
            "File times, modify dates and a stale GPS time must not make a capture-date conflict.");

    var twoDates = Engine().Resolve(laterTimes.Concat(new[]
    {
      Field("timestamp", "2019-06-15T14:32:00", "ExifIFD:DateTimeOriginal", "exif"),
      Field("timestamp", "2019-06-18T14:32:00", "ExifIFD:CreateDate", "exif"),
    }).ToArray(), DefaultResolutionRules.All);
    Require(twoDates.Decisions["captured_at"].HadConflicts, "Two embedded capture dates three days apart should still conflict.");

    var fileTimesOnly = Engine().Resolve(laterTimes.Take(2).ToArray(), DefaultResolutionRules.All);
    Require(
            fileTimesOnly.Decisions["captured_at"].Value == "2024-03-01T08:00:00Z"
                    && fileTimesOnly.Decisions["captured_at"].SelectedBy == "rule:captured_at:filesystem:filesystem:modified"
                    && !fileTimesOnly.Decisions["captured_at"].HadConflicts,
            "Without another date, the modified time should be the capture date, without a conflict.");
  }

  /// <summary>
  /// The IPTC date and time, the XMP digitized date and the FlashPix date are capture dates; an IPTC
  /// date without a time comes after every full capture date; a GPS time comes after names and paths
  /// but before the modify dates and the file times.
  /// </summary>
  private static void NewlyMappedDatesRankBetweenCaptureDatesAndFileTimes()
  {
    string Winner(params RawMetadataFieldRow[] fields) => Engine().Resolve(fields, DefaultResolutionRules.All).Decisions["captured_at"].SelectedBy;
    var modified = Field("timestamp", "2026-06-21T14:30:03Z", "filesystem:modified", "filesystem");
    var modifyDate = Field("timestamp", "2012-01-01T10:00:00", "IFD0:ModifyDate", "exif");
    var gps = Field("timestamp", "2011-03-04T19:51:40Z", "Composite:GPSDateTime", "composite");
    var fileName = Field("timestamp", "2011-03-04T12:00:00", "filename:compact_datetime", "filename");
    var iptcDay = Field("timestamp", "2011-03-19T00:00:00", "IPTC:DateCreated", "iptc");
    var takeout = Field("timestamp", "2011-03-19T11:44:54Z", "takeout:photoTakenTime.timestamp", "takeout");
    Require(Winner(modified, modifyDate, gps) == "rule:captured_at:composite:Composite:GPSDateTime", "A GPS time ranks above modify dates and file times.");
    Require(Winner(modified, gps, fileName) == "rule:captured_at:filename:*", "A date in the file name ranks above the GPS time.");
    Require(Winner(modified, gps, fileName, iptcDay) == "rule:captured_at:iptc:IPTC:DateCreated", "An IPTC capture day ranks above names, paths and the GPS time.");
    Require(Winner(iptcDay, takeout) == "rule:captured_at:takeout:*", "A full capture date ranks above an IPTC day without a time.");
    Require(
            Winner(iptcDay, Field("timestamp", "2011-03-19T11:44:54", "Composite:DateTimeOriginal", "composite"), Field("timestamp", "2011-03-19T11:44:54", "Composite:DateTimeCreated", "composite"))
                    == "rule:captured_at:composite:Composite:DateTimeCreated",
            "The IPTC date and time rank above the same date that exiftool also gives as DateTimeOriginal.");
    Require(
            Winner(modified, Field("timestamp", "2011-03-04T12:51:40-07:00", "XMP-exif:DateTimeDigitized", "xmp"), Field("timestamp", "2003-02-19T01:49:08", "FlashPix:CreateDate", "flashpix"))
                    == "rule:captured_at:xmp:XMP-exif:DateTimeDigitized",
            "The XMP digitized date is an embedded capture date.");
    Require(Winner(modified, Field("timestamp", "2003-02-19T01:49:08", "FlashPix:CreateDate", "flashpix")) == "rule:captured_at:flashpix:FlashPix:CreateDate", "The FlashPix creation date ranks above the file times.");
  }

  /// <summary>
  /// A date-only XMP-photoshop:DateCreated or IPTC:DateCreated gives the capture day, and the first
  /// capture date on that day with a time makes it precise; a date on another day, a modify date, a
  /// GPS time or a file time never does.
  /// </summary>
  private static void ACaptureDayTakesTheTimeOfACaptureDateOnTheSameDay()
  {
    MetadataResolutionResult Resolve(params RawMetadataFieldRow[] fields) => Engine().Resolve(fields, DefaultResolutionRules.All);
    var xmpDay = Field("timestamp", "2010-05-10T00:00:00", "XMP-photoshop:DateCreated", "xmp", raw: "2010:05:10");

    var iptcMoment = Resolve(xmpDay, Field("timestamp", "2010-05-10T20:11:28-05:00", "Composite:DateTimeCreated", "composite"))
            .Decisions["captured_at"];
    Require(
            iptcMoment.Value == "2010-05-10T20:11:28-05:00" && iptcMoment.SelectedBy == "rule:captured_at:composite:Composite:DateTimeCreated" && !iptcMoment.HadConflicts,
            $"A capture day should take the IPTC date and time of the same day, without a conflict; got {iptcMoment.Value} by {iptcMoment.SelectedBy}.");

    var first = Resolve(
            xmpDay,
            Field("timestamp", "2010-05-10T19:08:21", "XMP-exif:DateTimeOriginal", "xmp"),
            Field("timestamp", "2010-05-10T20:11:28-05:00", "Composite:DateTimeCreated", "composite")).Decisions["captured_at"];
    Require(first.Value == "2010-05-10T19:08:21", "The capture day should take the first capture date in rule order that falls on it.");

    var otherDay = Resolve(xmpDay, Field("timestamp", "2010-05-20T19:08:21", "XMP-exif:DateTimeOriginal", "xmp")).Decisions["captured_at"];
    Require(otherDay.Value == "2010-05-20T19:08:21" && otherDay.HadConflicts, "A recorded capture time on another day should win over the capture day and conflict with it.");

    var notCaptures = Resolve(
            xmpDay,
            Field("timestamp", "2010-05-10T10:00:00", "IFD0:ModifyDate", "exif"),
            Field("timestamp", "2010-05-10T11:00:00Z", "Composite:GPSDateTime", "composite"),
            Field("timestamp", "2010-05-10T12:00:00Z", "filesystem:modified", "filesystem")).Decisions["captured_at"];
    Require(notCaptures.Value == "2010-05-10T00:00:00", "A modify date, a GPS time or a file time should never set the time of a capture day.");

    var iptcDay = Resolve(
            Field("timestamp", "2010-09-05T00:00:00", "IPTC:DateCreated", "iptc", raw: "2010:09:05"),
            Field("timestamp", "2010-09-05T21:06:22-07:00", "XMP-xmp:CreateDate", "xmp")).Decisions["captured_at"];
    Require(iptcDay.Value == "2010-09-05T21:06:22-07:00" && !iptcDay.HadConflicts, "An IPTC capture day should take the creation time of the same evening, without a conflict.");
  }

  /// <summary>
  /// A day without a time covers the whole day, and a value without an offset is a clock time, not
  /// UTC: only dates more than a day apart conflict.
  /// </summary>
  private static void DaysAndClockTimesConflictOnlyBeyondADay()
  {
    bool Conflicts(params RawMetadataFieldRow[] fields) => Engine().Resolve(fields, DefaultResolutionRules.All).Decisions["captured_at"].HadConflicts;
    var day = Field("timestamp", "2010-09-05T00:00:00", "IPTC:DateCreated", "iptc", raw: "2010:09:05");
    Require(!Conflicts(day, Field("timestamp", "2010-09-06T20:00:00", "XMP-exif:DateTimeOriginal", "xmp")), "A time less than a day after the capture day should not conflict.");
    Require(Conflicts(day, Field("timestamp", "2010-09-07T01:00:00", "XMP-exif:DateTimeOriginal", "xmp")), "A time more than a day after the capture day should conflict.");
    Require(
            !Conflicts(Field("timestamp", "2024-01-01T23:00:00", "ExifIFD:DateTimeOriginal", "exif"), Field("timestamp", "2024-01-02T20:00:00-08:00", "XMP-exif:DateTimeOriginal", "xmp")),
            "A clock time without an offset should be compared by its clock time, not as UTC.");
    Require(
            Conflicts(Field("timestamp", "2024-01-01T23:00:00", "ExifIFD:DateTimeOriginal", "exif"), Field("timestamp", "2024-01-03T01:00:00", "ExifIFD:CreateDate", "exif")),
            "Two clock times more than a day apart should conflict.");
  }

  /// <summary>Tools round a duration differently: only half a second and 1 % apart is a conflict.</summary>
  private static void DurationsConflictOnlyBeyondTheTolerance()
  {
    static bool Conflicts(string decoded, string container) => Engine().Resolve(new[]
    {
      Field("duration", decoded, "ffprobe:format.duration", "container"),
      Field("duration", container, "QuickTime:Duration", "quicktime"),
    }, DefaultResolutionRules.All).Decisions["duration_seconds"].HadConflicts;

    var rounded = Engine().Resolve(new[]
    {
      Field("duration", "10.016667", "ffprobe:format.duration", "container"),
      Field("duration", "10.0166666666667", "QuickTime:Duration", "quicktime"),
    }, DefaultResolutionRules.All).Decisions["duration_seconds"];
    Require(rounded.Value == "10.016667" && rounded.SelectedBy == "rule:duration_seconds:container:ffprobe:format.duration" && !rounded.HadConflicts, "The decoded duration should win, and a rounding difference should not conflict.");
    Require(!Conflicts("10.0", "10.4") && Conflicts("10.0", "10.6"), "Short durations should conflict beyond half a second.");
    Require(!Conflicts("100.0", "100.9") && Conflicts("100.0", "101.5"), "Long durations should conflict beyond 1 %.");
  }

  /// <summary>
  /// A width pairs only with the height of its partner source, so an ExifIFD width never pairs with
  /// an IFD0 height and a Takeout EXIF latitude never pairs with a Takeout longitude of another block.
  /// </summary>
  private static void PairsDimensionsAndCoordinatesBySource()
  {
    var mixed = Engine().Resolve(new[]
    {
      Field("image_height", "120", "IFD0:ImageHeight", "exif"),
      Field("image_width", "4000", "ExifIFD:ExifImageWidth", "exif"),
    }, DefaultResolutionRules.All);
    Require(mixed.Decisions["width"].Value is null && mixed.Decisions["height"].Value is null, "Widths and heights of different sources must not pair.");

    var complete = Engine().Resolve(new[]
    {
      Field("image_width", "160", "IFD0:ImageWidth", "exif"),
      Field("image_height", "120", "IFD0:ImageHeight", "exif"),
      Field("image_width", "4000", "ExifIFD:ExifImageWidth", "exif"),
      Field("image_height", "3000", "ExifIFD:ExifImageHeight", "exif"),
    }, DefaultResolutionRules.All);
    Require(complete.Decisions["dimensions"].Value == "4000x3000", "The ExifIFD size should resolve before the IFD0 size, each with its own partner.");

    var onlyIfd0 = Engine().Resolve(new[]
    {
      Field("image_width", "7360", "IFD0:ImageWidth", "exif"),
      Field("image_height", "4912", "IFD0:ImageHeight", "exif"),
    }, DefaultResolutionRules.All);
    Require(
            onlyIfd0.Decisions["dimensions"].Value == "7360x4912" && onlyIfd0.Decisions["width"].SelectedBy == "rule:width:exif:IFD0:ImageWidth",
            "A file whose only size is in IFD0 should resolve it by rule.");

    var takeout = Engine().Resolve(new[]
    {
      Field("latitude", "59.91", "takeout:geoDataExif.latitude", "takeout"),
      Field("longitude", "10.75", "takeout:geoData.longitude", "takeout"),
    }, DefaultResolutionRules.All);
    Require(takeout.Decisions["latitude"].Value is null && takeout.Decisions["longitude"].Value is null, "Coordinates of different Takeout blocks must not pair.");
  }

  /// <summary>exiftool also reads videos; the size of the decoded video stream still wins.</summary>
  private static void VideoDimensionsComeFromTheDecodedStream()
  {
    var result = Engine().Resolve(new[]
    {
      Field("image_width", "1280", "File:ImageWidth", "file"),
      Field("image_height", "720", "File:ImageHeight", "file"),
      Field("image_width", "1920", "ffprobe:streams.video.width", "container"),
      Field("image_height", "1080", "ffprobe:streams.video.height", "container"),
    }, DefaultResolutionRules.All);
    Require(
            result.Decisions["width"].Value == "1920"
                    && result.Decisions["height"].Value == "1080"
                    && result.Decisions["width"].SelectedBy == "rule:width:container:ffprobe:streams.video.width",
            "A video's width and height should come from ffprobe before exiftool's file size.");
  }

  /// <summary>
  /// Aperture, exposure time, ISO, focal length and flash resolve by rule; invalid values fall
  /// through to the next source, and settings that disagree are no conflict.
  /// </summary>
  private static void CameraSettingsResolveByRuleAndNeverConflict()
  {
    var result = Engine().Resolve(new[]
    {
      Field("aperture", "0", "ExifIFD:FNumber", "exif"),
      Field("aperture", "-2.8", "IFD0:FNumber", "exif"),
      Field("aperture", "1.8", "Composite:Aperture", "composite"),
      Field("exposure_time", "0.004", "ExifIFD:ExposureTime", "exif"),
      Field("exposure_time", "0.5", "XMP-exif:ExposureTime", "xmp"),
      Field("iso", "0", "ExifIFD:ISO", "exif"),
      Field("iso", "406", "Composite:ISO", "composite"),
      Field("focal_length", "4.2", "ExifIFD:FocalLength", "exif"),
      Field("focal_length", "Infinity", "XMP-exif:FocalLength", "xmp"),
      Field("flash_fired", "2", "ExifIFD:Flash", "exif"),
      Field("flash_fired", "1", "XMP-exif:FlashFired", "xmp"),
      Field("altitude", "-12.5", "Composite:GPSAltitude", "composite"),
      Field("altitude", "high", "Composite:GPSAltitude", "xmp_sidecar"),
    }, DefaultResolutionRules.All);

    var aperture = result.Decisions["aperture"];
    Require(aperture.Value == "1.8" && aperture.SelectedBy == "rule:aperture:composite:Composite:Aperture", "A zero or negative f-number should fall through to the next aperture source.");
    var exposure = result.Decisions["exposure_time"];
    Require(exposure.Value == "0.004" && exposure.SelectedBy == "rule:exposure_time:exif:ExifIFD:ExposureTime" && !exposure.HadConflicts, "The EXIF exposure time should win, and a different XMP value is no conflict.");
    Require(result.Decisions["iso"].Value == "406" && result.Decisions["iso"].SelectedBy == "rule:iso:composite:Composite:ISO", "ISO 0 should fall through to the computed ISO.");
    Require(result.Decisions["focal_length"].Value == "4.2", "The focal length should resolve by rule.");
    var flash = result.Decisions["flash_fired"];
    Require(flash.Value == "1" && flash.SelectedBy == "rule:flash_fired:xmp:XMP-exif:FlashFired", "A flash value other than 0 or 1 should fall through to the next source.");
    Require(result.Decisions["altitude"].Value == "-12.5" && !result.Decisions["altitude"].HadConflicts, "An altitude should be a finite number; text is not an altitude.");
    Require(
            new[] { "aperture", "exposure_time", "iso", "focal_length", "flash_fired" }.All(MetadataResolutionEngine.IsPassThroughField)
                    && !MetadataResolutionEngine.IsPassThroughField("altitude"),
            "The camera settings are the pass-through fields.");

    var invalidOnly = Engine().Resolve(new[] { Field("iso", "-100", "ExifIFD:ISO", "exif"), Field("flash_fired", "yes", "ExifIFD:Flash", "exif") }, DefaultResolutionRules.All);
    Require(invalidOnly.Decisions["iso"].Value is null && invalidOnly.Decisions["flash_fired"].Value is null, "Invalid camera settings should leave the field empty.");
  }

  /// <summary>
  /// The rules pick the keyword source; the value is every keyword of that file and source, in
  /// order and without repeats. Another source with another keyword set is a conflict.
  /// </summary>
  private static void KeywordsKeepEveryKeywordOfTheWinningSource()
  {
    var embedded = new[]
    {
      Field("keywords", "beach", "XMP-dc:Subject", "xmp", index: 1),
      Field("keywords", "family", "XMP-dc:Subject", "xmp", index: 2),
      Field("keywords", "beach", "XMP-dc:Subject", "xmp", index: 3),
      Field("keywords", "summer", "XMP-dc:Subject", "xmp", index: 4),
      Field("keywords", "summer", "IPTC:Keywords", "iptc", index: 5),
      Field("keywords", "beach", "IPTC:Keywords", "iptc", index: 6),
    };
    var sidecar = new[]
    {
      Field("keywords", "Oslo", "XMP-dc:Subject", "xmp_sidecar", sourceFile: "photo.jpg.xmp", index: 7),
      Field("keywords", "Bodø", "XMP-dc:Subject", "xmp_sidecar", sourceFile: "photo.jpg.xmp", index: 8),
    };

    var fromSidecar = Engine().Resolve(embedded.Concat(sidecar).ToArray(), DefaultResolutionRules.All).Decisions["keywords"];
    Require(
            fromSidecar.Value == JsonSerializer.Serialize(new[] { "Oslo", "Bodø" }) && fromSidecar.SelectedBy == "rule:keywords:xmp_sidecar:XMP-dc:Subject",
            $"The sidecar keywords should win as a list of two. Got {fromSidecar.Value}.");
    Require(fromSidecar.HadConflicts, "Another source with another keyword set should be a conflict.");

    var fromFile = Engine().Resolve(embedded, DefaultResolutionRules.All).Decisions["keywords"];
    Require(
            fromFile.Value == "[\"beach\",\"family\",\"summer\"]" && fromFile.SelectedBy == "rule:keywords:xmp:XMP-dc:Subject",
            $"The embedded XMP list should win over the IPTC list, in order and without repeats. Got {fromFile.Value}.");
    Require(fromFile.HadConflicts, "An IPTC list without one of the XMP keywords should be a conflict.");

    var sameSet = Engine().Resolve(new[]
    {
      Field("keywords", "beach", "XMP-dc:Subject", "xmp", index: 1),
      Field("keywords", "summer", "XMP-dc:Subject", "xmp", index: 2),
      Field("keywords", "summer", "IPTC:Keywords", "iptc", index: 3),
      Field("keywords", "beach", "IPTC:Keywords", "iptc", index: 4),
      Field("keywords", "beach", "IPTC:Keywords", "iptc", index: 5),
    }, DefaultResolutionRules.All).Decisions["keywords"];
    Require(sameSet.Value == "[\"beach\",\"summer\"]" && !sameSet.HadConflicts, "Two sources with the same keyword set, in any order, should not conflict.");

    var single = Engine().Resolve(new[] { Field("keywords", "family", "IPTC:Keywords", "iptc") }, DefaultResolutionRules.All).Decisions["keywords"];
    Require(single.Value == "[\"family\"]" && !single.HadConflicts, "One keyword should be a list of one.");
  }

  private static void EvaluatesCandidatesWithPrecisionValidityPriorityAndConflictStatus()
  {
    var fields = new[]
    {
      Field("timestamp", "2024-06-15T14:30:00", "ExifIFD:DateTimeOriginal", "exif", index: 0),
      Field("timestamp", "2022-03-01T16:00:00", "XMP-xmp:CreateDate", "xmp", index: 1, raw: "2022:03:01 16:00:00"),
      Field("timestamp", "2024-06-01T00:00:00", "folder:year_month", "folder", index: 2, raw: "2024/06"),
      Field("timestamp", "2025-01-01T00:00:00Z", "filesystem:modified", "filesystem", index: 3),
      Field("timestamp", "2025-02-01T00:00:00", "IFD0:ModifyDate", "exif", index: 4),
      Field("timestamp", "1970-01-01T00:00:00Z", "QuickTime:CreateDate", "quicktime", index: 5, raw: "1970:01:01 00:00:00"),
      Field(FilenameDateParser.CaptureBoundName, "2024-12-01T00:00:00", "folder:import_day", "folder", index: 6),
    };
    var evaluated = Engine().EvaluateCandidates("captured_at", fields, DefaultResolutionRules.All);
    Require(evaluated.Count == 6, $"All 6 timestamp candidates should be returned; got {evaluated.Count}.");
    Require(evaluated[0] is { Source: "ExifIFD:DateTimeOriginal", Selected: true, Valid: true, Precision: "datetime", CountsAsConflict: false }, "The winning EXIF candidate must come first.");
    var xmp = evaluated.Single(c => c.Source == "XMP-xmp:CreateDate");
    Require(xmp is { Valid: true, Selected: false, Precision: "date", Value: "2022-03-01T00:00:00", CountsAsConflict: true }, $"Stand-in XMP date on another day should be date-only and mark conflict; got {xmp}.");
    var folder = evaluated.Single(c => c.Source == "folder:year_month");
    Require(folder is { Valid: true, Precision: "month", CountsAsConflict: false }, "Same-month folder date should have precision month and no conflict.");
    var modify = evaluated.Single(c => c.Source == "IFD0:ModifyDate");
    Require(modify is { Valid: true, CountsAsConflict: false }, "ModifyDate never counts as a capture-date conflict.");
    var fileTime = evaluated.Single(c => c.Source == "filesystem:modified");
    Require(fileTime is { Valid: false, CountsAsConflict: false }, "A filesystem timestamp past a capture bound must be marked invalid.");
    var epoch = evaluated.Single(c => c.Source == "QuickTime:CreateDate");
    Require(epoch is { Valid: false, CountsAsConflict: false }, "An epoch timestamp must be marked invalid.");
    Require(evaluated[^2].Valid == false && evaluated[^1].Valid == false, "Invalid candidates must sort after valid candidates.");

    // Non-date fields and pass-through fields.
    var isoEvaluated = Engine().EvaluateCandidates("iso", new[]
    {
      Field("iso", "100", "ExifIFD:ISO", "exif", index: 0),
      Field("iso", "200", "Composite:ISO", "composite", index: 1),
    }, DefaultResolutionRules.All);
    Require(isoEvaluated.Count == 2 && isoEvaluated[0].Selected && isoEvaluated.All(c => !c.CountsAsConflict && c.Precision is null), "Pass-through fields never conflict and have null precision.");
  }

  private static void KeepsResolutionInputPerFileByApiContract()
  {
    var resolve = typeof(MetadataResolutionEngine).GetMethod(nameof(MetadataResolutionEngine.Resolve));
    Require(resolve is not null && resolve.GetParameters().Length == 2 && resolve.GetParameters()[0].ParameterType == typeof(IReadOnlyList<RawMetadataFieldRow>), "Resolution should accept one caller-provided file field list and no database or duplicate-group input.");
    Require(typeof(MetadataResolutionEngine).GetFields(BindingFlags.Instance | BindingFlags.NonPublic).All(field => field.FieldType != typeof(string)), "Resolution should not retain a database path or file collection for cross-file lookup.");
  }

  private static void ComparesFixtureBackedCorpusSelections(string repoRoot)
  {
    foreach (var profile in new[] { "standard", "realworld", "negative", "extended-formats", "video" })
    {
      using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, "testdata", "expected", "resolution", $"{profile}.expected.json")));
      Require(document.RootElement.GetProperty("summary").GetProperty("resolution_mode").GetString() == "per_file", $"{profile} expectations should require per-file resolution.");
      var (relativePath, expectation) = document.RootElement.GetProperty("items")
              .EnumerateArray()
              .Select(item => (RelativePath: item.GetProperty("source").GetProperty("relative_path").GetString()!, Decision: item.GetProperty("resolution_expectations").GetProperty("mime_type")))
              .FirstOrDefault(entry => entry.Decision.TryGetProperty("selected_source", out var source)
                      && source.ValueKind == JsonValueKind.Object
                      && source.TryGetProperty("raw_fixture", out _)
                      && entry.Decision.GetProperty("value").ValueKind == JsonValueKind.String);
      if (expectation.ValueKind == JsonValueKind.Undefined)
      {
        Require(document.RootElement.GetProperty("items").GetArrayLength() > 0, $"{profile} expectations should provide resolution items.");
        continue;
      }
      var source = expectation.GetProperty("selected_source");
      var fixturePath = source.GetProperty("raw_fixture").GetString()!;
      using var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, fixturePath)));
      var parsed = fixture.RootElement.GetProperty("parsed_json");
      var toolRow = parsed.ValueKind == JsonValueKind.Array ? parsed[0] : parsed;
      var fields = EvidenceTestSupport.MapExiftoolOutput(relativePath, toolRow);
      var selectedBy = expectation.GetProperty("selected_by").GetString()!;
      Require(selectedBy.StartsWith("rule:", StringComparison.Ordinal), $"{profile} MIME expectation should use a structured rule selection.");
      var result = Engine().Resolve(fields, DefaultResolutionRules.All);
      var actual = result.Decisions["mime_type"];
      Require(actual.Value == expectation.GetProperty("value").GetString() && actual.SelectedBy == selectedBy, $"{profile} fixture MIME selection should match its resolution expectation.");
    }
  }

  private static MetadataResolutionEngine Engine() => new(() => TestNow);
  private static ResolutionRule Rule(string field, int priority, string category, string pattern) => new($"{field}_{priority}", field, priority, category, pattern);
  private static RawMetadataFieldRow Field(string name, string? value, string source, string category, double? confidence = 0.8, string sourceFile = "photo.jpg", int index = 0, string? raw = null) =>
          new(Guid.NewGuid().ToString("N"), name, value, "string", raw ?? value ?? "malformed", source, category, "test", sourceFile, confidence, "primary_file", index);
  private static void Require(bool condition, string message)
  {
    if (!condition) throw new InvalidOperationException(message);
  }
}
