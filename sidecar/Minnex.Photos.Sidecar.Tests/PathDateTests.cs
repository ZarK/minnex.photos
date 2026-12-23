using System.Text.Json;
using Minnex.Photos.Sidecar;

/// <summary>
/// Dates from file names and folder paths, without a library: the catalog of layouts and an
/// example for each, the file-name and folder parsers, the leading-number counter tests, the
/// verdicts of path date groups and the resolution rules for bounds, quiet folder dates and
/// sentinel camera times. Every name and value is synthetic.
/// </summary>
internal static class PathDateTests
{
  private static readonly DateTimeOffset TestNow = new(2026, 9, 29, 0, 0, 0, TimeSpan.Zero);
  private static readonly string Root = Path.Combine(Path.GetPathRoot(Path.GetTempPath())!, "library");

  /// <summary>An example path of each file-name layout, the make and sidecar it needs, and the date it gives (null for none).</summary>
  internal static readonly (string Id, string Path, string? Make, string? Sidecar, string? Moment)[] NameExamples =
  {
    ("sync-utc-suffix", "123456 (2016_10_11 12_34_56 UTC).jpg", null, null, null),
    ("facebook-id", "123456_10150203832140381_646890380_n.jpg", null, null, null),
    ("uuid", "123456ab-1c2d-3e4f-5a6b-7c8d9e0f1a2b.jpg", null, null, null),
    ("hex-id", "0123456789abcdef0123.jpg", null, null, null),
    ("epoch-ms-upload", "123456-1-1293840000000.jpg", null, null, "2011-01-01T00:00:00Z"),
    ("web-upload-id", "123456-47a1b2c3d4e5f.jpg", null, null, "2008-01-31T11:36:35Z"),
    ("facebook-save", "FB_IMG_1293840000000.jpg", null, null, "2011-01-01T00:00:00Z"),
    ("wechat-export", "mmexport1293840000000.jpg", null, null, "2011-01-01T00:00:00Z"),
    ("wechat-camera", "wx_camera_1293840000000.jpg", null, null, "2011-01-01T00:00:00Z"),
    ("xperia-export", "DSC_0001_exported_1293840000000.jpg", null, null, "2011-01-01T00:00:00Z"),
    ("epoch-ms-save", "1293840000000.jpg", null, null, "2011-01-01T00:00:00Z"),
    ("ios-screen-recording", "RPReplay_Final1293840000.mp4", null, null, "2011-01-01T00:00:00Z"),
    ("nothing-burst", "BURST1293840000000.jpg", null, null, "2011-01-01T00:00:00Z"),
    ("month-name-datetime-template", "2015-January-30_19-12-21.000_4000x3000_P1000123.JPG", null, null, "2015-01-30T19:12:21"),
    ("month-name-date-index", "2015-January-30 02_thumb.jpg", null, null, "2015-01-30T00:00:00"),
    ("whatsapp-android", "IMG-20190615-WA0001.jpg", null, null, "2019-06-15T00:00:00"),
    ("whatsapp-desktop", "WhatsApp Image 2019-06-15 at 2.32.00 PM.jpeg", null, null, "2019-06-15T14:32:00"),
    ("whatsapp-ios-export", "00000012-PHOTO-2019-06-15-14-32-00.jpg", null, null, "2019-06-15T14:32:00"),
    ("telegram-desktop", "photo_2019-06-15_14-32-00.jpg", null, null, "2019-06-15T14:32:00"),
    ("telegram-export", "photo_12@15-06-2019_14-32-00.jpg", null, null, "2019-06-15T14:32:00"),
    ("telegram-android", "Pictures/Telegram/IMG_20190615_143200_123.jpg", null, null, "2019-06-15T14:32:00"),
    ("instagram-android", "Pictures/Instagram/IMG_20190615_143200_123.jpg", null, null, "2019-06-15T14:32:00"),
    ("signal", "signal-2019-06-15-14-32-00-123.jpg", null, null, "2019-06-15T14:32:00"),
    ("photoshop-express", "PSX_20190615_143200.jpg", null, null, "2019-06-15T14:32:00"),
    ("inshot", "InShot_20190615_143200123.mp4", null, null, "2019-06-15T14:32:00"),
    ("syncthing-conflict", "holiday.sync-conflict-20190615-143200-ABCDEFG.jpg", null, null, "2019-06-15T14:32:00"),
    ("instag-save", "instaG_2019_06_15_14.32.00.jpg", null, null, "2019-06-15T14:32:00"),
    ("screen-recording-aosp", "screen-20190615-143200.mp4", null, null, "2019-06-15T14:32:00"),
    ("screen-recording-samsung", "Screen_Recording_20190615_143200_Chrome.mp4", null, null, "2019-06-15T14:32:00"),
    ("screen-recording-miui", "Screenrecorder-2019-06-15-14-32-00-123.mp4", null, null, "2019-06-15T14:32:00"),
    ("screen-recording-ios", "ScreenRecording_06-15-2019 14-32-00_1.mov", null, null, "2019-06-15T14:32:00"),
    ("screenshot-android-dashes", "Screenshot_2019-06-15-14-32-00.png", null, null, "2019-06-15T14:32:00"),
    ("screenshot-android", "Screenshot_20190615-143200.png", null, null, "2019-06-15T14:32:00"),
    ("screenshot-samsung-early", "SC20190615-143200.png", null, null, "2019-06-15T14:32:00"),
    ("screenshot-macos", "Screen Shot 2019-06-15 at 2.32.00 PM.png", null, null, "2019-06-15T14:32:00"),
    ("screenshot-windows", "Screenshot 2019-06-15 143200.png", null, null, "2019-06-15T14:32:00"),
    ("screenshot-dropbox", "Screenshot 2019-06-15 14.32.00.png", null, null, "2019-06-15T14:32:00"),
    ("screenshot-linux", "Screenshot from 2019-06-15 14-32-00.png", null, null, "2019-06-15T14:32:00"),
    ("screenshot-wow", "WoWScrnShot_061519_143200.jpg", null, null, "2019-06-15T14:32:00"),
    ("screenshot-steam", "20190615143200_1.jpg", null, null, "2019-06-15T14:32:00"),
    ("screenshot-nvidia", "Game 2019.06.15 - 14.32.00.01.png", null, null, "2019-06-15T14:32:00"),
    ("photo-booth", "Photo on 15-06-2019 at 14.32.jpg", null, null, "2019-06-15T14:32:00"),
    ("pixel-utc", "PXL_20210615_143200123.jpg", "Google", null, "2021-06-15T14:32:00Z"),
    ("pixel-name-local", "PXL_20210615_143200123.jpg", "motorola", null, "2021-06-15T14:32:00"),
    ("onedrive-ios", "20190615_143200123_iOS.jpg", null, null, "2019-06-15T14:32:00Z"),
    ("photoprism", "20190615_143200_ABCDEF12.jpg", null, null, "2019-06-15T14:32:00Z"),
    ("motorola-milliseconds", "IMG_20190615_143200123.jpg", null, null, "2019-06-15T14:32:00"),
    ("insta360", "VID_20190615_143200_00_001.insv", null, null, "2019-06-15T14:32:00"),
    ("android-panorama", "PANO_20190615_143200.jpg", null, null, "2019-06-15T14:32:00"),
    ("android-camera", "IMG_20190615_143200.jpg", null, null, "2019-06-15T14:32:00"),
    ("coloros", "IMG20190615143200.jpg", null, null, "2019-06-15T14:32:00"),
    ("asus", "P_20190615_143200.jpg", null, null, "2019-06-15T14:32:00"),
    ("pixel-burst", "00000IMG_00000_BURST20190615143200.jpg", null, null, "2019-06-15T14:32:00"),
    ("xperia-burst", "DSC_0001_BURST20190615143200123.jpg", null, null, "2019-06-15T14:32:00"),
    ("blackberry", "IMG00001-20190615-1432.jpg", null, null, "2019-06-15T14:32:00"),
    ("palm-pre", "PRE_2019-06-15-143200.jpg", null, null, "2019-06-15T14:32:00"),
    ("windows-phone", "WP_20160101_12_34_56_Pro.jpg", null, null, "2016-01-01T12:34:56"),
    ("windows-phone-date", "WP_20160101_001.jpg", null, null, "2016-01-01T00:00:00"),
    ("motorola-razr", "14-07-08_1942.jpg", null, null, "2008-07-14T19:42:00"),
    ("dji", "DJI_20190615143200_0001_D.JPG", null, null, "2019-06-15T14:32:00"),
    ("autographer", "B00000895_21I7IV_20170314_134407E.JPG", null, null, "2017-03-14T13:44:07"),
    ("narrative-clip-device", "event_140804_020028_0123456789abcdef0123456789abcdef.jpg", null, null, "2014-08-04T02:00:28Z"),
    ("narrative-uploader-2016", "2016/05/31/20160531_123827_000.jpg", null, MetadataSidecarDetector.LifelogMetaSidecarType, "2016-05-31T12:38:27Z"),
    ("narrative-uploader-2014", "2014/07/20/005655.jpg", null, MetadataSidecarDetector.LifelogMetaSidecarType, "2014-07-20T00:56:55Z"),
    ("nextbase", "240915_143027_001_FH.mp4", null, null, "2024-09-15T14:30:27"),
    ("dashcam-year-underscore", "2019_0615_143200_001.MP4", null, null, "2019-06-15T14:32:00"),
    ("blackvue", "20190615_143200_NF.mp4", null, null, "2019-06-15T14:32:00"),
    ("vantrue", "20190615_143200_0001_N.MP4", null, null, "2019-06-15T14:32:00"),
    ("thinkware", "REC_2019_06_15_14_32_00_F.MP4", null, null, "2019-06-15T14:32:00"),
    ("70mai", "NO20190615-143200-000001F.mp4", null, null, "2019-06-15T14:32:00"),
    ("mio", "FILE190615-143200F.MP4", null, null, "2019-06-15T14:32:00"),
    ("reolink", "RecM01_20190615_143200_143300_6D28808_1C4F6B.mp4", null, null, "2019-06-15T14:32:00"),
    ("ubia-dashcam", "230722/135033_001_002_F.mp4", null, null, "2023-07-22T13:50:33"),
    ("dahua-sd", "2019-06-15/001/dav/14/14.32.00-14.33.00[M][0@0][0].dav", null, null, "2019-06-15T14:32:00"),
    ("wyze-sd", "record/20190615/14/32.mp4", null, null, "2019-06-15T14:32:00"),
    ("yi-sd", "record/2019Y06M15D14H/32M00S.mp4", null, null, "2019-06-15T14:32:00"),
    ("blink-backup", "blink/19-06/15-14-32-00_front.mp4", null, null, "2019-06-15T14:32:00Z"),
    ("sd-viewer-month", "102002/30123456.JPG", null, null, "2002-10-30T12:34:56"),
    ("takeout-counter", "142-2012-06-01_14-03-22-edited.jpg", null, null, "2012-06-01T14:03:22"),
    ("prefix-iso-datetime", "VID-2012-06-01-14-03-22.mp4", null, null, "2012-06-01T14:03:22"),
    ("dropbox", "2012-06-01 14.03.22.jpg", null, null, "2012-06-01T14:03:22"),
    ("nextcloud-ios", "Photo 23-07-22 13-50-33 1234.jpg", null, null, "2023-07-22T13:50:33"),
    ("short-date-time", "110703 163026.jpg", null, null, "2011-07-03T16:30:26"),
    ("samsung", "20130601_140322.jpg", null, null, "2013-06-01T14:03:22"),
    ("iso-datetime", "2012-06-01_14-03-22_123_a.mp4", null, null, "2012-06-01T14:03:22"),
    ("iso-datetime-dashes", "2012-06-01-140322.jpg", null, null, "2012-06-01T14:03:22"),
    ("iso-date-only", "2012-06-01 party.jpg", null, null, "2012-06-01T00:00:00"),
    ("compact-datetime", "Kari 20120601 140322.jpg", null, null, "2012-06-01T14:03:22"),
    ("compact-date", "20120601.jpg", null, null, "2012-06-01T00:00:00"),
    ("ios-counter", "IMG_1234.PNG", null, null, null),
    ("camera-counter", "P1000123.JPG", null, null, null),
    ("kodak-counter", "100_0001.JPG", null, null, null),
    ("olympus-month-day", "P6150001.JPG", null, null, null),
  };

  public static void Run()
  {
    EveryLayoutReadsItsExample();
    LayoutsSharingASourceShareItsPrecision();
    FileNamesGiveCaptureTimesBoundsOrNothing();
    FileNameErrorsOfTheOldParserAreFixed();
    TheRenamedArchiveTemplateKeepsItsMarkers();
    FolderShapesGiveTheirDay();
    CardAndFormatFoldersAreSkipped();
    ImportFoldersGiveBoundsNotDays();
    YearsFromPathsAreKeptWhateverTheCameraSentinels();
    LeadingNumbersAndTheirCounterTests();
    VerdictsFollowTheirThresholds();
    ClassesComparePathsWithCameraTimes();
    TheLeadingTimeRuleReadsTheGroupChecks();
    BoundsRejectLaterFileTimes();
    QuietFolderDatesRaiseNoConflict();
    RefutedNamesAreNeverChosen();
    AConstantCameraTimeOfAModelIsNoCameraTime();
    AvchdStreamsGiveTheirCamcorderTime();
    RecordingsNamedAtTheirEndStartEarlier();
  }

  // ------------------------------------------------------------ catalog

  private static void EveryLayoutReadsItsExample()
  {
    var ids = PathDateCatalog.Names.Concat(PathDateCatalog.Folders).Concat(PathDateCatalog.LeadingTimes).Select(entry => entry.Id).ToArray();
    Require(ids.Distinct(StringComparer.Ordinal).Count() == ids.Length, "Catalog ids are unique.");
    var examples = NameExamples.ToDictionary(example => example.Id, StringComparer.Ordinal);
    foreach (var entry in PathDateCatalog.Names)
    {
      Require(examples.TryGetValue(entry.Id, out var example), $"The layout '{entry.Id}' has an example.");
      var sidecars = example.Sidecar is null ? Array.Empty<string>() : new[] { example.Sidecar };
      var date = FilenameDateParser.Read(InRoot(example.Path), example.Make, sidecars);
      Require(date?.Pattern.Id == entry.Id, $"'{example.Path}' is read by '{entry.Id}'; got '{date?.Pattern.Id}'.");
      var moment = date!.Moment?.ToString(date.IsUtc ? "yyyy-MM-dd'T'HH:mm:ss'Z'" : "yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
      Require(moment == example.Moment, $"'{example.Path}' gives {example.Moment ?? "no date"}; got {moment ?? "no date"}.");
      Require(entry.GivesDate == (example.Moment is not null) && (entry.GivesDate ? entry.Source.StartsWith("filename:", StringComparison.Ordinal) : entry.Source.Length == 0), $"'{entry.Id}' has a file-name source when it gives a date.");
    }

    Require(PathDateCatalog.Version >= 1 && PathDateCatalog.Folders.All(entry => entry.Source.Length == 0 || entry.Source.StartsWith("folder:", StringComparison.Ordinal)), "Folder layouts have folder sources.");
    Require(PathDateCatalog.MonthOf("juni") == 6 && PathDateCatalog.MonthOf("Jun.") == 6 && PathDateCatalog.MonthOf("mai") == 5 && PathDateCatalog.MonthOf("okt") == 10 && PathDateCatalog.MonthOf("desember") == 12, "Month names of en-US, nb-NO and nn-NO are known.");
  }

  private static void LayoutsSharingASourceShareItsPrecision()
  {
    foreach (var group in PathDateCatalog.Names.Where(entry => entry.GivesDate).GroupBy(entry => entry.Source, StringComparer.Ordinal))
    {
      Require(group.Select(entry => entry.Precision).Distinct().Count() == 1, $"Every layout of {group.Key} has one precision.");
    }

    Require(NameDatePrecision.ForSource("folder:iso_date@album") == "date" && NameDatePrecision.ForSource("folder:iso_date+filename_time@mixed") == "datetime", "A qualifier keeps the precision of its source.");
    Require(NameDatePrecision.ForSource("filename:compact_datetime@refuted") == "datetime" && NameDatePrecision.IsRefuted("filename:compact_datetime@refuted"), "A refuted name keeps its precision.");
  }

  // ------------------------------------------------------------ file names

  private static void FileNamesGiveCaptureTimesBoundsOrNothing()
  {
    Timestamp("2012-06-01_14-03-22.jpg", "filename:iso_8601", "2012-06-01T14:03:22");
    Timestamp("142-2012-06-01_14-03-22-edited.jpg", "filename:counter_iso_datetime", "2012-06-01T14:03:22");
    Timestamp("2012-06-01_14-03-22_123_a.mp4", "filename:iso_8601", "2012-06-01T14:03:22");
    Timestamp("VID-2012-06-01-14-03-22.mp4", "filename:prefix_iso_datetime", "2012-06-01T14:03:22");
    Timestamp("WP_20160101_12_34_56_Pro.jpg", "filename:windows_phone", "2016-01-01T12:34:56");

    // Messaging and app saves are bounds: taken on or before the day or time plus the zone margin.
    var whatsapp = FilenameDateParser.Parse(InRoot("IMG-20190615-WA0001.jpg")).Single();
    Require(whatsapp is { NormalizedName: "capture_bound", Source: "filename:whatsapp", NormalizedValue: "2019-06-16T14:00:00" }, $"A WhatsApp name is a bound at the end of its day plus 14 hours; got {whatsapp.NormalizedName} {whatsapp.NormalizedValue}.");
    var telegram = FilenameDateParser.Parse(InRoot("photo_2019-06-15_14-32-00.jpg")).Single();
    Require(telegram is { NormalizedName: "capture_bound", NormalizedValue: "2019-06-16T04:32:00" }, "A Telegram save time is a bound.");
    Require(FilenameDateParser.Parse(InRoot("Pictures/Telegram/IMG_20190615_143200_123.jpg")).Single().NormalizedName == "capture_bound"
        && FilenameDateParser.Parse(InRoot("DCIM/Camera/IMG_20190615_143200_123.jpg")).Single() is { NormalizedName: "timestamp", Source: "filename:compact_datetime" }, "The same name is a save in Telegram's folder and a capture elsewhere.");

    // Ids, counters and sync names give no date, and no leading time either.
    foreach (var name in new[] { "123456 (2016_10_11 12_34_56 UTC).jpg", "123456_10150203832140381_646890380_n.jpg", "123456ab-1c2d-3e4f-5a6b-7c8d9e0f1a2b.jpg", "IMG_1234.JPG", "DSC_0042.jpg" })
    {
      Require(FilenameDateParser.Parse(InRoot(name)).Count == 0 && FileNameTimes.Token(name) is null, $"'{name}' gives no date and no leading time.");
    }

    Require(FilenameDateParser.Parse(InRoot("123456-1-1293840000000.jpg")).Single().NormalizedName == "capture_bound" && FileNameTimes.Token("123456-1-1293840000000.jpg") is null, "An upload time in Unix milliseconds is a bound and no leading time.");
  }

  private static void FileNameErrorsOfTheOldParserAreFixed()
  {
    Require(FilenameDateParser.Parse(InRoot("PXL_20210615_143200123.jpg"), "Google").Single().NormalizedValue == "2021-06-15T14:32:00Z", "A Pixel name of a Google camera is UTC.");
    Require(FilenameDateParser.Parse(InRoot("PXL_20210615_143200123.jpg")).Single().NormalizedValue == "2021-06-15T14:32:00Z", "A Pixel name without a make is read as the Google camera writes it.");
    Require(FilenameDateParser.Parse(InRoot("PXL_20210615_143200123.jpg"), "motorola").Single() is { NormalizedValue: "2021-06-15T14:32:00", Source: "filename:pixel_local" }, "A Pixel name from a camera port on another make is local.");
    Require(FilenameDateParser.Parse(InRoot("20190615_143200123_iOS.jpg")).Single().NormalizedValue == "2019-06-15T14:32:00Z", "A OneDrive iOS upload name is UTC.");

    // Dates are read only where a layout puts them: never out of the middle of an id.
    Require(FilenameDateParser.Parse(InRoot("holiday 10150203832140381.jpg")).Count == 0 && FilenameDateParser.Parse(InRoot("scan_x20120601y.jpg")).Count == 0, "A date inside other digits or letters is no date.");
    Timestamp("20190615.jpg", "filename:compact_date", "2019-06-15T00:00:00");
    Timestamp("20190615_143200.jpg", "filename:compact_datetime", "2019-06-15T14:32:00");

    // Two-digit leading dates are dates, not times.
    Timestamp("240915_143027_001_FH.mp4", "filename:dashcam", "2024-09-15T14:30:27");
    Timestamp("23-07-22 13-50-33 1234.jpg", "filename:short_date_time", "2023-07-22T13:50:33");
    Require(FileNameTimes.Token("240915_143027_001_FH.mp4") is null && FileNameTimes.Token("23-07-22 13-50-33 1234.jpg") is null, "A leading two-digit-year date is no leading time.");
  }

  private static void TheRenamedArchiveTemplateKeepsItsMarkers()
  {
    var plain = FilenameDateParser.Parse(InRoot("2015-January-30_19-12-21.000_4000x3000_P1000123.JPG"));
    Require(plain.Count == 1 && plain[0] is { Source: "filename:month_name_datetime", NormalizedValue: "2015-01-30T19:12:21" }, "The month-name template gives its time.");

    var standIn = FilenameDateParser.Parse(InRoot("2015-January-30_16-00-00.777_4000x3000_IMG_1234.JPG")).Single();
    Require(standIn is { Source: "filename:month_name_date", NormalizedValue: "2015-01-30T16:00:00" } && NameDatePrecision.ForSource(standIn.Source) == "date", "The .777 marker at 16:00:00 is the day only.");
    var resolved = Resolve(Row(standIn));
    Require(resolved.Value == "2015-01-30T00:00:00" && CaptureDatePrecision.Of(resolved.SelectedCandidate) == "date", $"The day-only template resolves to its day; got {resolved.Value}.");

    var unknown = FilenameDateParser.Read(InRoot("2015-January-30_19-12-21.999_4000x3000_IMG_1234.JPG"))!;
    Require(unknown is { Marker: "999", Variant: "999" } && FilenameDateParser.Candidates(unknown, InRoot("x.jpg"))[0].ConfidenceHint == 0.2, "A .999 marker is a time of lower certainty, checked as its own group.");

    var embedded = FilenameDateParser.Parse(InRoot("2015-January-30_19-12-21.000_4000x3000_20130601_140322.jpg"));
    Require(embedded.Count == 2 && embedded[1] is { Source: "filename:embedded_compact_datetime", NormalizedValue: "2013-06-01T14:03:22" }, "The original name kept inside the template is read as a second source.");
  }

  // ------------------------------------------------------------ folders

  private static void FolderShapesGiveTheirDay()
  {
    foreach (var (folders, source) in new[]
    {
      ("2007-08-03 Trip", "folder:date_text"), ("2007-08-03 #2", "folder:date_text"), ("2007-08-03 (1)", "folder:date_text"),
      ("2007_08_03", "folder:iso_date"), ("20070803", "folder:yyyymmdd"), ("2007.08.03", "folder:iso_date"), ("2007-8-3", "folder:iso_date"),
      ("03.08.2007", "folder:dmy"), ("Tur 03.08.2007", "folder:dmy"), ("3 Aug 2007", "folder:dd_mon_yyyy"), ("3. august 2007", "folder:dd_mon_yyyy"), ("Aug 3, 2007", "folder:dd_mon_yyyy"),
      ("2007/August/03", "folder:year_month_day_nested"), ("2007/08 August/03", "folder:year_month_day_nested"), ("2007/(08) August/03", "folder:year_month_day_nested"),
      ("2007/2007-08/03", "folder:year_month_day_nested"), ("2007/08/03 Trip", "folder:year_month_day_nested"), ("2007/8/3", "folder:year_month_day_nested"),
      ("2007/08/2007-08-03", "folder:year_month_day_nested"), ("Party 2007-08-03", "folder:date_text"),
    })
    {
      var date = FolderDateParser.Find(InRoot(folders + "/IMG_0001.JPG"));
      Require(date is { Precision: "date" } && date.Value == new DateTime(2007, 8, 3) && date.Source == source && !date.Bound, $"'{folders}' names 3 August 2007 as {source}; got {date?.Source} {date?.Value:yyyy-MM-dd} {date?.Precision}.");
    }

    Require(FolderDateParser.Find(InRoot("20160512-101530/IMG_1234.JPG")) is null, "An import session folder outside an Apple library names no day.");
    Require(FolderDateParser.Find(InRoot("000000/123456.JPG")) is null && FolderDateParser.Find(InRoot("00000000/123456.JPG")) is null && FolderDateParser.Find(InRoot("2002/000000/123456.JPG")) is null, "A folder of an unset camera clock names no day, and no folder above it does either.");
    Require(FolderDateParser.Find(InRoot("10302002/123456.JPG")) is { Source: "folder:mmddyyyy" } sdViewer && sdViewer.Value == new DateTime(2002, 10, 30), "A month-first date folder holding six-digit time names is read month first.");
    Require(FolderDateParser.Find(InRoot("10302002/P1000123.JPG")) is not { Precision: "date" }, "An eight-digit folder is read month first only with the tool's time names.");
    Require(FolderDateParser.Find(InRoot("07/08/03/IMG_0001.JPG")) is { Source: "folder:ymd_two_digit" } twoDigit
        && PathTimes.FolderUseOf(twoDigit, PathTimeVerdicts.Unverified) == FolderUse.None
        && PathTimes.FolderUseOf(twoDigit, PathTimeVerdicts.Capture) == FolderUse.DayCapture, "Two-digit year folders give a day only when the group's camera times prove them.");

    // A day beats a nearer month or year of the same year; the nearest folder wins otherwise.
    Require(FolderDateParser.Find(InRoot("2007-08-03 Trip/Photos 2007/IMG_0001.JPG")) is { Precision: "date" }, "A day beats a nearer year folder of the same year.");
    Require(FolderDateParser.Find(InRoot("2007-08-03/Photos 2019/IMG_0001.JPG")) is { Precision: "year" } nearYear && nearYear.Value.Year == 2019, "A nearer year folder of another year wins over a farther day.");
    Require(FolderDateParser.Find(InRoot("2019/2019-06/Trip/IMG_0001.JPG")) is { Precision: "month", Source: "folder:year_month" }, "A month folder with its year above names the month.");
  }

  private static void CardAndFormatFoldersAreSkipped()
  {
    foreach (var path in new[] { "2007/08/03/100_PANA/P1000123.JPG", "2007/08/03/DCIM/100PANA/P1000123.JPG", "2007/08/03/RAW/P1000123.RW2", "2015/06/01/PRIVATE/AVCHD/BDMV/STREAM/00000.MTS" })
    {
      var date = FolderDateParser.Find(InRoot(path));
      Require(date is { Source: "folder:year_month_day_nested", DirectlyAbove: true } && date.Value.Year is 2007 or 2015, $"'{path}' is dated by the day above its card folders; got {date?.Source}.");
    }

    Require(FolderDateParser.Find(InRoot("2007/08/03/Party/IMG_0001.JPG")) is { Precision: "month" }, "Year, month and day levels need the day right above the file (card folders aside).");
    Require(FolderDateParser.Find(InRoot("2007-08-03/Party/IMG_0001.JPG")) is { Precision: "date", DirectlyAbove: false }, "A day folder further up still dates the file, but not right above it.");

    // A folder that starts with a year is a dated folder, never a card folder to skip.
    foreach (var name in new[] { "2012Oslo", "2012_Aug", "2012_ski" })
    {
      Require(FolderDateParser.Find(InRoot($"Photos/{name}/IMG_0001.JPG")) is { Precision: "year", Source: "folder:year_in_name" } year && year.Value.Year == 2012, $"'{name}' names its year.");
    }

    Require(FolderDateParser.Find(InRoot("2007/08/03/2012Oslo/152300_a.jpg")) is not { DirectlyAbove: true, Precision: "date" }, "A day folder above a year-named folder is not right above the file.");
  }

  private static void ImportFoldersGiveBoundsNotDays()
  {
    var session = FolderDateParser.Find(InRoot("Lib.photoslibrary/Masters/2016/05/12/20160512-101530/IMG_1234.JPG"))!;
    Require(session is { Source: "folder:import_session", Bound: true } && session.Value == new DateTime(2016, 5, 12, 10, 15, 30), "An Apple Photos import session is a bound at its session time.");
    var bound = FolderDateParser.Candidates(session, InRoot("x.jpg"), PathTimes.FolderUseOf(session, PathTimeVerdicts.Capture), null).Single();
    Require(bound is { NormalizedName: "capture_bound", NormalizedValue: "2016-05-13T00:15:30" }, $"The session bound adds the zone margin; got {bound.NormalizedName} {bound.NormalizedValue}.");
    Require(FolderDateParser.Find(InRoot("Lib.photoslibrary/Masters/2016/05/12/20160512-101530/Edits/IMG_1234.JPG")) is { Source: "folder:import_session" }, "A file inside a session folder is read too.");
    Require(FolderDateParser.Find(InRoot("iPhoto Library/Masters/2009/Roll 12/IMG_1234.JPG")) is { Source: "folder:import_year", Bound: true, Precision: "year" }, "An upgraded library's Masters year folder is an import year.");
    Require(FolderDateParser.Find(InRoot("Lib.photoslibrary/Masters/2016/05/12/IMG_1234.JPG")) is { Source: "folder:import_session", Bound: true, Precision: "date" } copied && copied.Value == new DateTime(2016, 5, 12), "Masters day folders copied without their session are import days too.");

    var import = FolderDateParser.Find(InRoot("2012-06-01 Import/IMG_0001.JPG"))!;
    Require(import is { Bound: true, Source: "folder:date_text" } && PathTimes.FolderUseOf(import, PathTimeVerdicts.Unverified) == FolderUse.Bound && PathTimes.FolderUseOf(import, PathTimeVerdicts.Capture) == FolderUse.DayCapture, "A folder named as an import is a bound until its camera times prove capture days.");
    Require(FolderDateParser.Find(InRoot("2012-06-01_Import/IMG_0001.JPG")) is { Bound: true } && FolderDateParser.Find(InRoot("Backup_2012-06-01/IMG_0001.JPG")) is { Bound: true }
        && FolderDateParser.Find(InRoot("2012-06-01 Importantes/IMG_0001.JPG")) is { Bound: false }, "Arrival words count between underscores, and only as whole words.");
    Require(FolderDateParser.Find(InRoot("Jottacloud 2019-05-02/IMG_0001.JPG")) is { Bound: true } && FolderDateParser.Find(InRoot("Previous Libraries 2019/IMG_0001.JPG")) is { Bound: true, Precision: "year" }, "Copy and backup folder names are bounds.");

    var plain = FolderDateParser.Find(InRoot("2012-06-01/IMG_0001.JPG"))!;
    Require(PathTimes.FolderUseOf(plain, PathTimeVerdicts.Import) == FolderUse.Bound && PathTimes.FolderUseOf(plain, PathTimeVerdicts.Album) == FolderUse.DayAlbum && PathTimes.FolderUseOf(plain, PathTimeVerdicts.Mixed) == FolderUse.DayMixed && PathTimes.FolderUseOf(plain, PathTimeVerdicts.Unverified) == FolderUse.Day, "A group's day verdict decides how its folder dates are used.");
  }

  private static void YearsFromPathsAreKeptWhateverTheCameraSentinels()
  {
    foreach (var (path, year) in new[] { ("2001/IMG_0001.JPG", 2001), ("1975/scan001.tif", 1975), ("2000/IMG_0001.JPG", 2000), ("1880/scan.tif", 1880) })
    {
      var candidate = FolderDateParser.Parse(InRoot(path)).Single();
      var decision = Resolve(Row(candidate));
      Require(decision.Value is { } value && value.StartsWith(year.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal), $"'{path}' gives the year {year}; got {decision.Value}.");
    }

    var monthOfSentinel = Resolve(Row(FolderDateParser.Parse(InRoot("2004/01/IMG_0001.JPG")).Single()));
    Require(monthOfSentinel.Value == "2004-01-15T12:00:00" || monthOfSentinel.Value == "2004-01-01T00:00:00", $"A month folder of January 2004 is kept; got {monthOfSentinel.Value}.");
    var camera = Resolve(Field("2001-01-01T00:00:05", "ExifIFD:DateTimeOriginal", "exif"), Row(FolderDateParser.Parse(InRoot("2003/IMG_0001.JPG")).Single()));
    Require(camera.Value!.StartsWith("2003", StringComparison.Ordinal), "A reset camera clock still counts as no camera time; the folder dates the file.");
  }

  // ------------------------------------------------------------ leading numbers

  private static void LeadingNumbersAndTheirCounterTests()
  {
    Require(FileNameTimes.Token("152300.jpg") is { Time: { } digits } && digits == new TimeSpan(15, 23, 0), "A name of six digits is a leading time.");
    Require(FileNameTimes.Token("15.23.00.jpg")?.Time == new TimeSpan(15, 23, 0) && FileNameTimes.Token("15-23-00.jpg")?.Time == new TimeSpan(15, 23, 0) && FileNameTimes.Token("152300.MTS") is not null, "Separated and video leading times are read.");
    Require(FileNameTimes.Token("152300ab.jpg") is not null && FileNameTimes.Token("123456ab-1c2d-3e4f-5a6b-7c8d9e0f1a2b.jpg") is null, "A letter after the digits is fine; a UUID is no leading number.");

    var day = new DateOnly(2007, 8, 3);
    Require(FileNameTimes.Series(new[] { "152300.jpg", "153012.jpg", "160145.jpg" }, day).Passes, "Three shots of times are a series.");
    Require(FileNameTimes.Series(new[] { "152300.JPG", "152300.RW2", "153012.JPG", "153012.RW2" }, day).Rejection == SeriesCheck.Few, "Two shots in four files are too few.");
    Require(FileNameTimes.Series(Enumerable.Range(0, 123).Select(index => $"{index:D6}.png"), null).Rejection == SeriesCheck.Invalid, "Frame numbers from 000000 reach 000060, which is no time.");
    Require(FileNameTimes.Series(Enumerable.Range(100001, 45).Select(index => $"{index}.jpg"), day).Rejection == SeriesCheck.Steps, "Numbers that step by one are counters, even when every one reads as a time.");
    Require(FileNameTimes.Series(new[] { "030214_IMG_0123.JPG", "030214_IMG_0124.JPG", "030214_IMG_0125.JPG" }, new DateOnly(2003, 2, 14)).Rejection == SeriesCheck.Date, "The folder's own date written short is no time.");
    Require(FileNameTimes.Series(new[] { "140322_a.jpg", "140322_b.jpg", "150000_c.jpg", "160000_d.jpg" }, day).Rejection == SeriesCheck.Shared, "One number on half the shots is a prefix.");
    Require(FileNameTimes.Series(new[] { "152300.jpg", "153012.jpg", "160145.jpg", "123456_10150203832140381_646890380_n.jpg" }, day).Rejection == SeriesCheck.Negative, "An id among the names makes the numbers ids.");
    Require(FileNameTimes.SeriesCertainty(3) == 0.20 && FileNameTimes.SeriesCertainty(5) == 0.25 && FileNameTimes.SeriesCertainty(20) == 0.30, "Certainty grows with the series.");
  }

  // ------------------------------------------------------------ verdicts

  private static void VerdictsFollowTheirThresholds()
  {
    PathTimeCounts Days(long compared, long same, long adjacent = 0, long later = 0, long earlier = 0) => new(compared, same, adjacent, later, earlier, 0, 0, 0, 0);
    Require(PathTimeVerdicts.Day(Days(4, 4), PathTimeVerdicts.Unverified) == PathTimeVerdicts.Unverified, "Four compared files judge nothing.");
    Require(PathTimeVerdicts.Day(Days(10, 8, 1), PathTimeVerdicts.Unverified) == PathTimeVerdicts.Capture, "Nine in ten on the day or beside it near midnight make capture days.");
    Require(PathTimeVerdicts.Day(Days(10, 0, 0, 10), PathTimeVerdicts.Unverified) == PathTimeVerdicts.Import && PathTimeVerdicts.Day(Days(10, 2, 0, 0, 8), PathTimeVerdicts.Unverified) == PathTimeVerdicts.Album && PathTimeVerdicts.Day(Days(10, 5, 0, 3, 2), PathTimeVerdicts.Unverified) == PathTimeVerdicts.Mixed, "Later dates are imports, earlier ones albums, the rest mixed.");
    Require(PathTimeVerdicts.Day(Days(100, 87), PathTimeVerdicts.Capture) == PathTimeVerdicts.Capture && PathTimeVerdicts.Day(Days(100, 92), PathTimeVerdicts.Mixed) == PathTimeVerdicts.Mixed && PathTimeVerdicts.Day(Days(100, 96), PathTimeVerdicts.Mixed) == PathTimeVerdicts.Capture, "A verdict moves only past the hysteresis.");

    PathTimeCounts Tokens(long compared, long agree, long invalid = 0) => new(0, 0, 0, 0, 0, compared, invalid, compared, agree);
    Require(PathTimeVerdicts.Token(Tokens(2, 2), null) == PathTimeVerdicts.Proven && PathTimeVerdicts.Token(Tokens(10, 9), null) == PathTimeVerdicts.Proven && PathTimeVerdicts.Token(Tokens(1, 1), null) == PathTimeVerdicts.Unverified, "Two agreeing pairs and nine in ten prove a group's numbers.");
    Require(PathTimeVerdicts.Token(Tokens(5, 0), null) == PathTimeVerdicts.Refuted && PathTimeVerdicts.Token(Tokens(3, 2), null) == PathTimeVerdicts.Unverified, "Fewer than half agreeing refutes the numbers.");
    Require(PathTimeVerdicts.Token(Tokens(4, 0), (-2, 4)) == PathTimeVerdicts.Offset(-2) && PathTimeVerdicts.OffsetHours(PathTimeVerdicts.Offset(-2)) == -2, "Pairs that share a whole-hour offset prove the numbers with it.");
    Require(PathTimeVerdicts.Token(Tokens(0, 0, invalid: 1), null) == PathTimeVerdicts.Veto && PathTimeVerdicts.Token(Tokens(2, 2, invalid: 1), null) == PathTimeVerdicts.Proven, "An impossible number vetoes an unproven group.");

    PathTimeCounts Names(long compared, long exact, long zone = 0, long lag = 0, long early = 0) => new(compared, exact, zone, lag, early, 0, 0, 0, 0);
    Require(PathTimeVerdicts.Name(Names(10, 10), PathTimeVerdicts.Unverified) == PathTimeVerdicts.Capture && PathTimeVerdicts.Name(Names(10, 1, 0, 9), PathTimeVerdicts.Unverified) == PathTimeVerdicts.Event && PathTimeVerdicts.Name(Names(10, 2, 0, 3, 5), PathTimeVerdicts.Unverified) == PathTimeVerdicts.Refuted && PathTimeVerdicts.Name(Names(10, 7, 0, 3), PathTimeVerdicts.Unverified) == PathTimeVerdicts.Mixed, "Name verdicts: capture times, event times, refuted, mixed.");
    Require(PathTimeVerdicts.Name(Names(10, 1, 9), PathTimeVerdicts.Unverified) == PathTimeVerdicts.Mixed, "Names whole quarter hours off still name the capture: mixed, not refuted.");
  }

  private static void ClassesComparePathsWithCameraTimes()
  {
    var day = FolderDateParser.Find(InRoot("2007/08/03/IMG_0001.JPG"))!;
    Require(PathTimes.DayClass(day, new DateTime(2007, 8, 3, 12, 0, 0)) == "same" && PathTimes.DayClass(day, new DateTime(2007, 8, 2, 22, 0, 0)) == "adjacent" && PathTimes.DayClass(day, new DateTime(2007, 8, 4, 2, 0, 0)) == "adjacent", "Near midnight a day off is beside the folder's day.");
    Require(PathTimes.DayClass(day, new DateTime(2007, 8, 2, 12, 0, 0)) == "later" && PathTimes.DayClass(day, new DateTime(2007, 8, 4, 12, 0, 0)) == "earlier", "Otherwise the folder is dated later or earlier than the camera time.");
    var year = FolderDateParser.Find(InRoot("2016/IMG_0001.JPG"))!;
    Require(PathTimes.DayClass(year, new DateTime(2016, 7, 1)) == "same" && PathTimes.DayClass(year, new DateTime(2012, 7, 1)) == "later", "A year folder compares years.");

    Require(PathTimes.TokenClass(new TimeSpan(15, 23, 0), new TimeSpan(15, 23, 1)) == ("agree", null) && PathTimes.TokenClass(new TimeSpan(0, 0, 0), new TimeSpan(23, 59, 59)) == ("agree", null), "A leading time within a second agrees, also across midnight.");
    Require(PathTimes.TokenClass(new TimeSpan(13, 23, 0), new TimeSpan(15, 23, 0)) == ("offset", -2) && PathTimes.TokenClass(new TimeSpan(15, 20, 0), new TimeSpan(15, 23, 0)) == ("other", null), "Whole hours off is an offset; anything else is another time.");

    var samsung = FilenameDateParser.Read(InRoot("20130601_140322.jpg"))!;
    Require(PathTimes.NameClass(samsung, samsung.Moment!.Value, new DateTime(2013, 6, 1, 14, 3, 21), null) == "exact" && PathTimes.NameClass(samsung, samsung.Moment.Value, new DateTime(2013, 6, 1, 12, 3, 22), null) == "zone", "A name within its window is exact; whole quarter hours off is a zone.");
    Require(PathTimes.NameClass(samsung, samsung.Moment.Value, new DateTime(2013, 5, 30, 9, 0, 0), null) == "lag" && PathTimes.NameClass(samsung, samsung.Moment.Value, new DateTime(2013, 6, 2, 9, 0, 0), null) == "early", "A later name lags; an earlier one is early.");
    Require(PathTimes.CameraMoment(new FileCaptureTime("2019-06-15T14:32:00", 120, false, "datetime", "camera", "ExifIFD:DateTimeOriginal", false, null, null)) is { OffsetMinutes: 120 }
        && PathTimes.CameraMoment(new FileCaptureTime("2019-06-15T14:32:00", null, false, "datetime", "camera", "IFD0:ModifyDate", false, null, null)) is null
        && PathTimes.CameraMoment(new FileCaptureTime("2019-06-15T14:32:00", 0, true, "datetime", "camera", "QuickTime:CreateDate", false, null, null)) is null
        && PathTimes.CameraMoment(new FileCaptureTime("2019-06-15", null, false, "date", "camera", "ExifIFD:DateTimeOriginal", true, null, null)) is null, "Only a recorded local moment is compared: no save time, UTC time or stand-in.");
    var pixel = FilenameDateParser.Read(InRoot("PXL_20210615_123200123.jpg"), "Google")!;
    Require(PathTimes.NameClass(pixel, pixel.Moment!.Value, new DateTime(2021, 6, 15, 14, 32, 1), 120) == "exact", "A UTC name compares with the camera's instant when its offset is known.");
  }

  private static void TheLeadingTimeRuleReadsTheGroupChecks()
  {
    var path = InRoot("images/italy/2007/08/03/152300_img1234.png");
    var facts = new PathTimeFacts("source", "images/italy/2007/08/03", null, null, Array.Empty<string>());
    var unit = PathTimes.Read(path, facts, new PathTimeTestLookup()).FolderUnit!;
    Require(PathTimes.Read(path, facts, new PathTimeTestLookup()) is { Time: null, TimeDecision: "series_few" }, "A lone file of an unproven group gets no time.");
    Require(PathTimes.Read(path, facts, PathTimeTestLookup.SeriesOf(3)).Time is { Certainty: 0.20, Basis: "series" }, "A series of three gives its time at low certainty.");
    Require(PathTimes.Read(path, facts, new PathTimeTestLookup().With(unit, PathTimeCounts.Empty, token: PathTimeVerdicts.Proven)).Time is { Certainty: PathTimes.ProvenCertainty, Basis: "context" }, "A group whose camera times prove the numbers gives even a lone file its time.");
    Require(PathTimes.Read(path, facts, PathTimeTestLookup.SeriesOf(20).With(unit, PathTimeCounts.Empty, token: PathTimeVerdicts.Refuted)) is { Time: null, TimeDecision: "refuted" }, "A group whose camera times disagree gives no time, whatever its series.");
    Require(PathTimes.Read(path, facts, PathTimeTestLookup.SeriesOf(20).With(unit, PathTimeCounts.Empty, token: PathTimeVerdicts.Veto)) is { Time: null, TimeDecision: "veto" }, "An impossible number anywhere in an unproven group makes all numbers counters.");
    Require(PathTimes.Read(path, facts, PathTimeTestLookup.SeriesOf(20).With(unit, PathTimeCounts.Empty, day: PathTimeVerdicts.Import)) is { Time: null, FolderUse: FolderUse.Bound }, "An import group's day never takes a time.");
    Require(PathTimes.Read(path, facts, PathTimeTestLookup.SeriesOf(20).With(unit, PathTimeCounts.Empty, day: PathTimeVerdicts.Album)).Time is null
        && PathTimes.Read(path, facts, PathTimeTestLookup.SeriesOf(20).With(unit, PathTimeCounts.Empty, day: PathTimeVerdicts.Album, token: PathTimeVerdicts.Proven)).Time is not null, "An album group's day takes a time only when its numbers are proven.");
    var offset = PathTimes.Read(path, facts, new PathTimeTestLookup().With(unit, PathTimeCounts.Empty, token: PathTimeVerdicts.Offset(-2)));
    Require(offset.Time is { Certainty: PathTimes.OffsetCertainty, OffsetHours: -2 } && offset.Candidates(path).Single().NormalizedValue == "2007-08-03T17:23:00", "A proven offset shifts the name to the camera clock.");
    var camera = new PathTimeTestLookup();
    camera.ProvenCameras.Add("acme|snap 1");
    Require(PathTimes.Read(path, facts with { CameraKey = "acme|snap 1" }, camera).Time is { Basis: "camera" }, "A proven camera gives its lone file a time.");
    Require(PathTimes.Read(InRoot("images/italy/2007/08/03/Party/152300_img1234.png"), facts, PathTimeTestLookup.SeriesOf(20)).Time is null
        && PathTimes.Read(InRoot("images/2007-08-03/Party/152300_img1234.png"), facts, PathTimeTestLookup.SeriesOf(20)) is { Time: null, Folder.IsDay: true }, "A time joins only the day folder right above the file.");
  }

  // ------------------------------------------------------------ resolution

  private static void BoundsRejectLaterFileTimes()
  {
    var session = FolderDateParser.Find(InRoot("Lib.photoslibrary/Masters/2016/05/12/20160512-101530/IMG_1234.JPG"))!;
    var bound = Row(FolderDateParser.Candidates(session, InRoot("x.jpg"), FolderUse.Bound, null).Single());
    var late = Resolve(bound, Field("2016-06-01T09:00:00Z", "filesystem:modified", "filesystem"));
    Require(late.Value is null && late.Warnings.Any(warning => warning.WarningType == "capture_bound"), $"A file time after the import session is a copy time: no capture time remains; got {late.Value}.");
    var early = Resolve(bound, Field("2016-06-01T09:00:00Z", "filesystem:modified", "filesystem"), Field("2016-05-10T08:00:00Z", "filesystem:created", "filesystem"));
    Require(early.Value == "2016-05-10T08:00:00Z", $"The earliest file time before the bound is used; got {early.Value}.");
    var camera = Resolve(bound, Field("2015-07-01T10:00:00", "ExifIFD:DateTimeOriginal", "exif"));
    Require(camera.Value == "2015-07-01T10:00:00" && !camera.HadConflicts, "The camera time wins, and a bound raises no conflict.");
    var cameraAfter = Resolve(bound, Field("2016-07-01T10:00:00", "ExifIFD:DateTimeOriginal", "exif"));
    Require(cameraAfter.Value == "2016-07-01T10:00:00" && cameraAfter.HadConflicts, "A camera time after the import session still wins, and the disagreement is shown.");
    Require(!Resolve(bound, Field("2016-05-12T23:30:00", "ExifIFD:DateTimeOriginal", "exif")).HadConflicts, "A camera time within the zone margin of the session is no disagreement.");
  }

  private static void QuietFolderDatesRaiseNoConflict()
  {
    var camera = Field("2012-06-05T10:00:00", "ExifIFD:DateTimeOriginal", "exif");
    Require(Resolve(camera, Field("2012-06-01T00:00:00", "folder:iso_date", "folder")).HadConflicts, "A capture-day folder days away from the camera time is a conflict.");
    Require(!Resolve(camera, Field("2012-06-01T00:00:00", "folder:iso_date@album", "folder")).HadConflicts && !Resolve(camera, Field("2012-06-01T00:00:00", "folder:iso_date@mixed", "folder")).HadConflicts, "An album or mixed group's date is no conflict.");
    Require(Resolve(Field("2012-06-01T00:00:00", "folder:iso_date@album", "folder")).Value == "2012-06-01T00:00:00", "Without a better source the album date still dates the file.");
  }

  private static void RefutedNamesAreNeverChosen()
  {
    var refuted = Field("2012-06-01T14:03:22", "filename:compact_datetime@refuted", "filename");
    Require(Resolve(refuted, Field("2012-06-01T00:00:00", "folder:iso_date", "folder")).Value == "2012-06-01T00:00:00", "A refuted name is never chosen; the folder day is.");
    var withCamera = Resolve(Field("2012-06-05T10:00:00", "ExifIFD:DateTimeOriginal", "exif"), refuted);
    Require(withCamera.Value == "2012-06-05T10:00:00" && !withCamera.HadConflicts, "A refuted name raises no conflict either.");
  }

  private static void AConstantCameraTimeOfAModelIsNoCameraTime()
  {
    var sentinel = Field("2008-03-18T04:02:12", "ExifIFD:DateTimeOriginal", "exif");
    var named = Field("2011-07-03T16:30:26", "filename:short_date_time", "filename");
    var model = new RawMetadataFieldRow("model", "camera_model", "GT360", "string", "GT360", "IFD0:Model", "exif", "exiftool", "photo.jpg", 0.9, "primary_file", 9);
    Require(Resolve(sentinel, named, model).Value == "2011-07-03T16:30:26", "The constant camera time of that phone is no camera time; its name dates the photo.");
    Require(Resolve(sentinel, named).Value == "2008-03-18T04:02:12", "The same time from another camera is a camera time.");
  }

  private static void AvchdStreamsGiveTheirCamcorderTime()
  {
    var mapped = MapExiftool("00000.MTS", new Dictionary<string, object> { ["H264:DateTimeOriginal"] = "2015:06:01 14:03:22+02:00", ["H264:Make"] = 259 });
    var decision = new MetadataResolutionEngine(() => TestNow).Resolve(mapped, DefaultResolutionRules.All);
    Require(decision.Decisions["captured_at"].Value == "2015-06-01T14:03:22+02:00" && decision.Decisions["captured_at"].SelectedCandidate!.Source == "H264:DateTimeOriginal", $"The AVCHD recording time is the capture time; got {decision.Decisions["captured_at"].Value}.");
    Require(decision.Decisions["camera_make"].Value == "Panasonic", "The camcorder maker code names its make.");
    Require(FileCaptureTimes.From(decision.Decisions["captured_at"], "00000.MTS") is { IsCameraMoment: true, IsUtc: false, OffsetMinutes: 120 }, "It is a camera moment in local time with its offset, so it can prove a folder group.");

    var summer = MapExiftool("00001.MTS", new Dictionary<string, object> { ["H264:DateTimeOriginal"] = "2015:06:01 14:03:22+01:00 DST", ["H264:Model"] = "HDR-CX550" });
    Require(summer.Single(field => field.Source == "H264:DateTimeOriginal").NormalizedValue == "2015-06-01T14:03:22+02:00", "Summer time adds its hour to the standard zone.");
  }

  private static void RecordingsNamedAtTheirEndStartEarlier()
  {
    var withDuration = MapExiftool("screen-20190615-143200.mp4", new Dictionary<string, object> { ["QuickTime:Duration"] = 90.4 });
    Require(withDuration.Single(field => field.Source == "filename:screen_recording_end").NormalizedValue == "2019-06-15T14:30:30", "A recording named at its end starts its duration earlier.");
    var without = MapExiftool("screen-20190615-143200.mp4", new Dictionary<string, object>());
    Require(without.Single(field => field.Source == "filename:screen_recording_end").NormalizedName == "capture_bound", "Without a duration the end is a bound.");
  }

  // ------------------------------------------------------------ support

  private static IReadOnlyList<RawMetadataFieldRow> MapExiftool(string relativePath, Dictionary<string, object> tags) =>
      EvidenceTestSupport.MapExiftoolOutput(relativePath, JsonDocument.Parse(JsonSerializer.Serialize(tags)).RootElement.Clone());

  private static void Timestamp(string fileName, string source, string value)
  {
    var fields = FilenameDateParser.Parse(InRoot(fileName));
    Require(fields.Count >= 1 && fields[0] is { NormalizedName: "timestamp" } field && field.Source == source && field.NormalizedValue == value, $"'{fileName}' should give {value} from {source}; got {string.Join(", ", fields.Select(entry => $"{entry.NormalizedName} {entry.Source} {entry.NormalizedValue}"))}.");
  }

  private static string InRoot(string relativePath) => Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));

  private static RawMetadataFieldRow Row(RawMetadataFieldWrite field) =>
      new(Guid.NewGuid().ToString("N"), field.NormalizedName, field.NormalizedValue, field.ValueType, field.RawValue, field.Source, field.SourceCategory, field.ExtractedByAdapter, field.SourceFile, field.ConfidenceHint, field.RecordRelationship, 0);

  private static RawMetadataFieldRow Field(string value, string source, string category) =>
      new(Guid.NewGuid().ToString("N"), "timestamp", value, "datetime", value, source, category, "test", "photo.jpg", 0.8, "primary_file", 0);

  private static ResolutionDecision Resolve(params RawMetadataFieldRow[] fields) =>
      new MetadataResolutionEngine(() => TestNow).Resolve(fields.Select((field, index) => field with { FieldIndex = index }).ToArray(), DefaultResolutionRules.All).Decisions["captured_at"];

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
