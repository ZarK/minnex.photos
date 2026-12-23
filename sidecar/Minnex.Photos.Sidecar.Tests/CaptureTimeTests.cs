using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

/// <summary>
/// Capture time per file copy: stand-in times, date-only values against recorded times, sources,
/// fractions, month folders, file-name times in a series, rough dates and the time a minnex item
/// takes from its file copies.
/// </summary>
internal static class CaptureTimeTests
{
  private static readonly DateTimeOffset TestNow = new(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);

  public static void Run()
  {
    StandInTimesAreRecognizedByClockAndFraction();
    AStandInTimeResolvesToItsDayWithoutATime();
    AStandInTimeNeverOutranksARecordedTime();
    ADateOnlyValueNeverOutranksAFullCaptureTime();
    FileCaptureTimeCarriesSourceOffsetFractionAndMonthFolder();
    ALeadingNumberCountsAsATimeOnlyInASeriesOfTimes();
    ResolveTakesFileNameTimesOnlyFromASeriesInTheFolder();
    RoughDatesOrderByTheirRepresentativeMoment();
    MergedTimePrefersTheCameraFileWithAFraction();
    TheOldestTimeWinsNotTheShownFiles();
    OneOldOriginalBeatsManyLaterDuplicates();
    AnExportTwoHoursAndOneSecondOffIsTheSameInstant();
    EpochDaysAreNoTime();
    EmbeddedTimesBeatFileNameAndFileDates();
    SidecarAndOsxPhotosDatesAreNotCameraMomentsAndNeverPoisonPathTimeUnits();
  }

  private static void StandInTimesAreRecognizedByClockAndFraction()
  {
    Require(StandInTimes.IsStandIn("2014-07-12T16:00:00", "2014:07:12 16:00:00"), "16:00:00 without a fraction is a stand-in.");
    Require(StandInTimes.IsStandIn("2014-07-12T16:00:00", "2014:07:12 16:00:00.000"), "16:00:00 with a fraction of zeros is a stand-in.");
    Require(StandInTimes.IsStandIn("2014-07-12T16:00:00+02:00", "2014:07:12 16:00:00.777+02:00"), "16:00:00.777 is the stand-in an older tool wrote.");
    Require(!StandInTimes.IsStandIn("2014-07-12T16:00:00", "2014:07:12 16:00:00.12"), "16:00:00 with a real fraction is a moment.");
    Require(StandInTimes.IsStandIn("2014-07-12T00:00:00", "2014:07:12 00:00:00"), "Midnight to the second is a stand-in.");
    Require(!StandInTimes.IsStandIn("2014-07-12T00:00:00", "2014:07:12 00:00:00.777"), "Only 16:00:00 takes the .777 stand-in fraction.");
    Require(!StandInTimes.IsStandIn("2014-07-12T16:00:01", "2014:07:12 16:00:01"), "Any other second is a moment.");
    Require(!StandInTimes.IsStandIn("2014-07-12T12:00:00", "2014:07:12 12:00:00"), "Noon is a moment.");
    Require(StandInTimes.RealFraction("00") is null && StandInTimes.RealFraction("034") == "034", "A fraction of zeros is no fraction; real digits are kept as written.");
    Require(Math.Abs(StandInTimes.FractionSeconds("034") - 0.034) < 1e-12, "A fraction's digits read as a decimal fraction of a second.");

    var fileTime = Field("2014-07-12T16:00:00Z", "filesystem:modified", "filesystem");
    Require(!CaptureDatePrecision.IsStandIn(fileTime) && CaptureDatePrecision.Of(fileTime) == "datetime", "A file time is never a stand-in.");
    var named = Field("2014-07-12T16:00:00", "filename:compact_datetime", "filename", raw: "20140712_160000");
    Require(CaptureDatePrecision.Of(named) == "date", "A stand-in time in a file name is date-only too.");
  }

  private static void AStandInTimeResolvesToItsDayWithoutATime()
  {
    foreach (var (value, raw) in new[]
    {
      ("2014-07-12T16:00:00", "2014:07:12 16:00:00"),
      ("2014-07-12T16:00:00", "2014:07:12 16:00:00.777"),
      ("2014-07-12T00:00:00", "2014:07:12 00:00:00.00"),
    })
    {
      var decision = Resolve(Field(value, "Composite:SubSecDateTimeOriginal", "composite", raw: raw));
      Require(decision.Value == "2014-07-12T00:00:00" && CaptureDatePrecision.Of(decision.SelectedCandidate) == "date", $"'{raw}' should resolve to its day with precision date; got {decision.Value}.");
      var time = FileCaptureTimes.From(decision, "export/IMG_0001.JPG");
      Require(time is { Local: "2014-07-12", Precision: "date", StandIn: true, Source: "camera", Subsecond: null }, $"'{raw}' should read as a stand-in day recorded by the camera; got {time}.");
    }

    var real = Resolve(Field("2014-07-12T16:00:00", "Composite:SubSecDateTimeOriginal", "composite", raw: "2014:07:12 16:00:00.345"));
    Require(real.Value == "2014-07-12T16:00:00" && CaptureDatePrecision.Of(real.SelectedCandidate) == "datetime", "A real fraction makes 16:00:00 a moment.");
    Require(FileCaptureTimes.From(real, null) is { Local: "2014-07-12T16:00:00.345", Subsecond: "345", StandIn: false }, "The moment keeps its fraction.");
  }

  private static void AStandInTimeNeverOutranksARecordedTime()
  {
    var standIn = Field("2014-07-12T16:00:00", "ExifIFD:DateTimeOriginal", "exif", raw: "2014:07:12 16:00:00");

    var recorded = Resolve(standIn, Field("2014-07-11T21:40:03+02:00", "Keys:CreationDate", "quicktime"));
    Require(recorded.Value == "2014-07-11T21:40:03+02:00", $"A recorded time from another source should win over a stand-in, whatever its day; got {recorded.Value}.");

    var named = Resolve(standIn, Field("2014-07-12T09:15:00", "filename:compact_datetime", "filename", raw: "20140712_091500"));
    Require(named.Value == "2014-07-12T09:15:00", "A file-name time on the stand-in's day should give the day its time.");

    var otherDayName = Resolve(standIn, Field("2014-08-01T09:15:00", "filename:compact_datetime", "filename", raw: "20140801_091500"));
    Require(otherDayName.Value == "2014-07-12T00:00:00", "A file-name time on another day should not replace a recorded day.");

    var fileTime = Resolve(standIn, Field("2014-07-12T10:00:00Z", "filesystem:modified", "filesystem"));
    Require(fileTime.Value == "2014-07-12T00:00:00" && fileTime.SelectedCandidate!.Source == "ExifIFD:DateTimeOriginal", "A file time should never give a stand-in day its time.");
  }

  private static void ADateOnlyValueNeverOutranksAFullCaptureTime()
  {
    var day = Field("2010-05-10T00:00:00", "XMP-photoshop:DateCreated", "xmp", raw: "2010:05:10");

    var utcVideo = Resolve(day, Field("2010-05-09T23:30:00Z", "QuickTime:CreateDate", "quicktime", raw: "2010:05:09 23:30:00"));
    Require(utcVideo.Value == "2010-05-09T23:30:00Z", $"A full capture time should win over a date-only XMP date even on another day; got {utcVideo.Value}.");

    var xmpTime = Resolve(day, Field("2010-05-12T08:00:00", "XMP-exif:DateTimeOriginal", "xmp"));
    Require(xmpTime.Value == "2010-05-12T08:00:00" && xmpTime.HadConflicts, "The full time wins and the disagreement stays a conflict.");

    var alone = Resolve(day, Field("2010-05-11T08:00:00", "IFD0:ModifyDate", "exif"));
    Require(alone.Value == "2010-05-10T00:00:00", "A modify date is not a capture time and leaves the day.");
  }

  private static void FileCaptureTimeCarriesSourceOffsetFractionAndMonthFolder()
  {
    var withOffset = FileCaptureTimes.From(Resolve(Field("2021-03-04T10:11:12+01:00", "Composite:SubSecDateTimeOriginal", "composite", raw: "2021:03:04 10:11:12.05+01:00")), "2021/03/IMG_1.HEIC");
    Require(withOffset is { Local: "2021-03-04T10:11:12.05", OffsetMinutes: 60, IsUtc: false, Source: "camera", SourceKey: "Composite:SubSecDateTimeOriginal", FolderMonth: null }, $"A camera time keeps its offset and fraction; got {withOffset}.");

    var utc = FileCaptureTimes.From(Resolve(Field("2021-03-04T10:11:12Z", "QuickTime:CreateDate", "quicktime", raw: "2021:03:04 10:11:12")), "2021/05/clip.mov");
    Require(utc is { Local: "2021-03-04T10:11:12", OffsetMinutes: 0, IsUtc: true, FolderMonth: "2021-05" }, $"A UTC video date is marked UTC, and a disagreeing month folder is kept; got {utc}.");

    var negative = FileCaptureTimes.From(Resolve(Field("2021-03-04T10:11:12-07:00", "XMP-exif:DateTimeOriginal", "xmp")), null);
    Require(negative.OffsetMinutes == -420, "A negative offset is kept in minutes.");

    var named = FileCaptureTimes.From(Resolve(Field("2019-06-15T14:32:00", "filename:compact_datetime", "filename", raw: "20190615_143200")), "20190615_143200.jpg");
    Require(named is { Source: "file_name", Precision: "datetime" }, "A file-name time has the file-name source.");

    var folderMonth = FileCaptureTimes.From(Resolve(Field("2019-06-01T00:00:00", "folder:year_month_nested", "folder", raw: "2019/06")), "2019/06/scan.tif");
    Require(folderMonth is { Source: "folder", Precision: "month", Local: "2019-06-15T12:00:00", FolderMonth: null }, $"A month folder dates by its representative moment; got {folderMonth}.");

    var fileDate = FileCaptureTimes.From(Resolve(Field("2020-01-02T03:04:05Z", "filesystem:modified", "filesystem")), null);
    Require(fileDate is { Source: "file_date", IsUtc: true, StandIn: false }, "A file time has the file-date source.");

    Require(FileCaptureTimes.From(Resolve(), null) == FileCaptureTime.None, "No date gives no capture time.");
  }

  private static void ALeadingNumberCountsAsATimeOnlyInASeriesOfTimes()
  {
    Require(FileNameTimes.LeadingTime("152300_img1234.jpg")?.Time == new TimeSpan(15, 23, 0), "A leading six-digit number reads as a time.");
    Require(FileNameTimes.LeadingTime("256100_img.jpg") is null && FileNameTimes.HasLeadingNumber("256100_img.jpg"), "A leading number that is no time is still a leading number.");
    Require(FileNameTimes.HasLeadingNumber("100001.jpg") && FileNameTimes.LeadingTime("152300.jpg")?.Time == new TimeSpan(15, 23, 0), "A name of digits only starts with a leading number; the counter tests, not the missing suffix, tell counters apart.");
    Require(!FileNameTimes.HasLeadingNumber("img_152300.jpg") && !FileNameTimes.HasLeadingNumber("1523001.jpg"), "A number inside the name, or one of seven digits, is no leading number.");
    Require(!FileNameTimes.SeriesReadsAsTimes(new[] { "152300_img1234.jpg", "IMG_0001.JPG" }), "A lone file is never a series.");
    Require(!FileNameTimes.SeriesReadsAsTimes(new[] { "152300_a.jpg", "153012_b.jpg", "IMG_0001.JPG" }), "Two names are not a series yet.");
    Require(FileNameTimes.SeriesReadsAsTimes(new[] { "152300_a.jpg", "153012_b.jpg", "160000_c.jpg", "IMG_0001.JPG" }), "Three names that all read as times are a series of times.");
    Require(!FileNameTimes.SeriesReadsAsTimes(new[] { "152300_a.jpg", "153012_b.jpg", "160000_c.jpg", "236000_d.jpg" }), "One number that cannot be a time makes the series counters.");
  }

  private static void ResolveTakesFileNameTimesOnlyFromASeriesInTheFolder()
  {
    using var media = MetadataEvidenceTestSupport.CreateEmptyRoot();
    using var database = MetadataEvidenceTestSupport.CreateDatabase();
    var lone = Path.Combine(media.Path, "a", "2007", "08", "03");
    var series = Path.Combine(media.Path, "b", "2007", "08", "04");
    var counters = Path.Combine(media.Path, "c", "2007", "08", "05");
    var files = new[]
    {
      Path.Combine(lone, "152300_img1234.jpg"), Path.Combine(lone, "IMG_0001.JPG"),
      Path.Combine(series, "091500_a.jpg"), Path.Combine(series, "101010_b.jpg"), Path.Combine(series, "173059_c.jpg"),
      // A subfolder between the series' names in path order: its numbers are another folder's series.
      Path.Combine(series, "0sub", "250000_z.jpg"), Path.Combine(series, "0sub", "deeper", "260000_y.jpg"),
      Path.Combine(counters, "101500_x.jpg"), Path.Combine(counters, "101560_y.jpg"), Path.Combine(counters, "101600_z.jpg"),
    };
    foreach (var file in files)
    {
      Directory.CreateDirectory(Path.GetDirectoryName(file)!);
      File.WriteAllBytes(file, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
    }

    var items = MetadataEvidenceTestSupport.SeedDiscoveredFiles(database.Path, media.Path, files);
    using var connection = PipelineSqlite.OpenRead(database.Path);
    var rows = items.Select(item => ImportDiscoveryRepository.ReadDiscoveredFile(connection, item.DiscoveredFileId!)!).ToArray();
    foreach (var row in rows)
    {
      EvidenceTestSupport.StoreEvidence(database.Path, row, new Dictionary<string, object> { ["File:FileType"] = "JPEG" });
    }

    var inputs = ResolutionFieldBatchReader.Read(connection, rows);
    string? CaptureOf(string name)
    {
      var row = rows.Single(row => Path.GetFileName(row.DiscoveredFilePath) == name);
      return Resolve(inputs[row.RevisionId].Candidates.ToArray()).Value;
    }

    Require(CaptureOf("152300_img1234.jpg") == "2007-08-03T00:00:00", "A lone photo with a leading number gets its folder's day and no time.");
    Require(CaptureOf("091500_a.jpg") == "2007-08-04T09:15:00" && CaptureOf("173059_c.jpg") == "2007-08-04T17:30:59", "Each file of a series of times gets the day and its time.");
    Require(CaptureOf("101500_x.jpg") == "2007-08-05T00:00:00", "A series with a number that cannot be a time gives none of its files a time.");

    var record = new MetadataEvidenceQueries(database.Path).GetRawMetadataRecord(rows.Single(row => Path.GetFileName(row.DiscoveredFilePath) == "091500_a.jpg").FileCopyId, null, new RawMetadataCollectionPage(500, 0));
    Require(record.Fields.Any(field => field.Source == "folder:year_month_day_nested+filename_time" && field.NormalizedValue == "2007-08-04T09:15:00"), "The metadata record shows the candidates that resolution reads, with the series check of the folder.");
  }

  private static void RoughDatesOrderByTheirRepresentativeMoment()
  {
    Require(RoughDate.OfMonth(1987, 7).MomentText == "1987-07-15T12:00:00", "A month orders on its 15th at noon.");
    Require(RoughDate.OfSeason(1987, "winter").MomentText == "1987-01-15T12:00:00" && RoughDate.OfSeason(1987, "autumn").MomentText == "1987-10-15T12:00:00", "A season orders in its middle month; winter of a year sorts in January.");
    Require(RoughDate.OfYear(1987).MomentText == "1987-07-01T12:00:00" && RoughDate.About(1987).MomentText == "1987-07-01T12:00:00", "A year and around a year order on 1 July.");
    Require(RoughDate.OfRange(1985, 1990).MomentText == "1988-07-01T12:00:00" && RoughDate.OfRange(1989, 1985).MomentText == "1987-07-01T12:00:00", "A range orders in its middle year, halves rounded up, and is stored in order.");
    Require(RoughDate.OfRange(1989, 1985) is { FromYear: 1985, ToYear: 1989 }, "A reversed range is stored in order.");
    Require(RoughDate.OfYear(1849).Problem(2026) is not null && RoughDate.OfYear(2027).Problem(2026) is not null && RoughDate.OfYear(1850).Problem(2026) is null, "Years run from 1850 to this year.");
    Require(RoughDate.OfMonth(1987, 13).Problem(2026) is not null && RoughDate.OfSeason(1987, "monsoon").Problem(2026) is not null, "A month and a season must exist.");
    Require(CapturePrecision.IsRough("season") && !CapturePrecision.IsRough("date") && CapturePrecision.All.Count == 8, "Eight precisions, five of them rough.");
  }

  private static void MergedTimePrefersTheCameraFileWithAFraction()
  {
    var original = Copy("original", Camera("2019-05-04T14:03:22.51", "51"));
    var utcExport = Copy("export", Camera("2019-05-04T13:03:22", null));
    var merged = CopyCaptureTimes.Merge(new[] { utcExport, original });
    Require(merged.CopyId == "original", "An export an hour earlier on another clock is the same instant; the camera file whose time has a fraction tells it.");

    var older = Copy("older", Camera("2019-05-04T10:00:00", null));
    Require(CopyCaptureTimes.Merge(new[] { original, older }).CopyId == "older", "A fraction never beats an older time of another instant.");

    var app = Copy("app", Camera("2019-05-04T14:03:22", null), cameraOrigin: false);
    Require(CopyCaptureTimes.Merge(new[] { app, utcExport }).CopyId == "export", "A file saved from an app is the same instant as the camera file an hour off; the camera file's clock tells it.");

    var asideOriginal = original with { SetAside = true };
    Require(CopyCaptureTimes.Merge(new[] { asideOriginal, utcExport }).CopyId == "export", "A file set aside gives nothing while another file remains.");
    Require(CopyCaptureTimes.Merge(new[] { asideOriginal }).CopyId == "original", "When every file is set aside, all of them count.");
  }

  private static void TheOldestTimeWinsNotTheShownFiles()
  {
    var standIn = Copy("shown", new FileCaptureTime("2014-07-12", null, false, "date", "camera", "ExifIFD:DateTimeOriginal", true, null, null));
    var fileDate = Copy("copy", new FileCaptureTime("2016-01-02T10:00:00", 0, true, "datetime", "file_date", "filesystem:modified", false, null, null));
    var named = Copy("named", new FileCaptureTime("2014-07-12T09:15:00", null, false, "datetime", "file_name", "filename:compact_datetime", false, null, null));
    Require(CopyCaptureTimes.Merge(new[] { standIn, fileDate, named }).CopyId == "named", "Without embedded moments, a time from a file name beats a later file date and a stand-in.");
    Require(CopyCaptureTimes.Merge(new[] { fileDate, standIn }).CopyId == "copy", "A file date that is a real moment beats a stand-in.");
    Require(CopyCaptureTimes.Merge(new[] { standIn }).CopyId == "shown", "With nothing better, the stand-in is the item's time.");
    var edit = Copy("edit", Camera("2013-07-05T22:15:09", null), cameraOrigin: false);
    var plain = Copy("plain", Camera("2010-01-24T18:28:49", null), cameraOrigin: false);
    Require(CopyCaptureTimes.Merge(new[] { edit, plain }).CopyId == "plain", "The oldest time wins whichever file shows the photo.");
  }

  private static void OneOldOriginalBeatsManyLaterDuplicates()
  {
    var original = Copy("original", Camera("2010-01-24T18:28:49", null), cameraOrigin: false);
    var copies = Enumerable.Range(1, 5).Select(index => Copy($"copy-{index}", Camera($"2013-07-05T22:15:0{index}.{index}0", $"{index}0"))).ToArray();
    var merged = CopyCaptureTimes.Merge(copies.Append(original).ToArray());
    Require(merged is { CopyId: "original", Time.Local: "2010-01-24T18:28:49" }, "One original with the oldest time beats five later camera copies with fractions.");
  }

  private static void AnExportTwoHoursAndOneSecondOffIsTheSameInstant()
  {
    var original = Copy("original", Camera("2019-05-04T14:03:22.51", "51"));
    var export = Copy("export", new FileCaptureTime("2019-05-04T12:03:21", 0, true, "datetime", "camera", "QuickTime:CreateDate", false, null, null), cameraOrigin: false);
    Require(CopyCaptureTimes.Merge(new[] { export, original }).CopyId == "original", "An export on the UTC clock two hours and a second earlier is the same instant, told on the camera's clock.");
    var rounded = Copy("rounded", new FileCaptureTime("2019-05-04T14:04:40", null, false, "datetime", "camera", "ExifIFD:DateTimeOriginal", false, null, null), cameraOrigin: false);
    Require(CopyCaptureTimes.SameInstant(original.Time, rounded.Time), "A time 78 s off is the same instant.");
    var further = Copy("further", new FileCaptureTime("2019-05-04T12:01:21", 0, true, "datetime", "camera", "QuickTime:CreateDate", false, null, null), cameraOrigin: false);
    Require(CopyCaptureTimes.Merge(new[] { further, original }).CopyId == "further", "Two hours and two minutes earlier is another instant, and the oldest wins.");
    var days = Copy("days", Camera("2019-05-01T14:03:22", null));
    Require(!CopyCaptureTimes.SameInstant(original.Time, days.Time), "Three days apart is never one instant, however whole the hours.");
  }

  private static void EpochDaysAreNoTime()
  {
    var dos = Copy("dos", Camera("1980-01-01T00:00:00", null));
    var unix = Copy("unix", Camera("1970-01-01T01:00:00", null));
    var mac = Copy("mac", Camera("1904-01-01T12:00:00", null));
    var ancient = Copy("ancient", Camera("1601-01-01T00:00:00", null));
    var fileDate = Copy("file-date", new FileCaptureTime("2012-06-01T10:00:00", 0, true, "datetime", "file_date", "filesystem:modified", false, null, null), cameraOrigin: false);
    Require(new[] { dos, unix, mac, ancient }.All(copy => CopyCaptureTimes.IsNoise(copy.Time)) && !CopyCaptureTimes.IsNoise(fileDate.Time), "Epoch days and years before photographs are noise.");
    Require(CopyCaptureTimes.Merge(new[] { dos, unix, mac, ancient, fileDate }).CopyId == "file-date", "Noise never wins; the file date is the only real moment.");
    Require(CopyCaptureTimes.Merge(new[] { dos }).Time.Local is null, "A file with only an epoch day has no time.");

    // An epoch read on a clock behind UTC falls on the evening before it.
    var newYork = Copy("new-york", Camera("1969-12-31T19:00:00", null));
    var hawaii = Copy("hawaii", new FileCaptureTime("1979-12-31T14:00:00", null, false, "datetime", "file_date", "filesystem:modified", false, null, null), cameraOrigin: false);
    var dayBefore = Copy("day-before", new FileCaptureTime("1903-12-31", null, false, "date", "camera", "IPTC:DateCreated", false, null, null), cameraOrigin: false);
    Require(new[] { newYork, hawaii, dayBefore }.All(copy => CopyCaptureTimes.IsNoise(copy.Time)), "The 14 hours before an epoch day, and the day before it alone, are noise.");
    var morning = Copy("morning", Camera("1969-12-31T09:59:59", null));
    Require(!CopyCaptureTimes.IsNoise(morning.Time), "A morning more than 14 hours before an epoch is a real time.");
    Require(CopyCaptureTimes.Merge(new[] { newYork, hawaii, fileDate }).CopyId == "file-date", "An epoch on the evening before never wins as the oldest time.");
  }

  private static void EmbeddedTimesBeatFileNameAndFileDates()
  {
    var embedded = Copy("embedded", Camera("2015-03-01T10:00:00", null), cameraOrigin: false);
    var named = Copy("named", new FileCaptureTime("2014-01-01T08:00:00", null, false, "datetime", "file_name", "filename:compact_datetime", false, null, null));
    var fileDate = Copy("file-date", new FileCaptureTime("2013-02-02T09:00:00", 0, true, "datetime", "file_date", "filesystem:modified", false, null, null));
    Require(CopyCaptureTimes.Merge(new[] { named, fileDate, embedded }).CopyId == "embedded", "An embedded time beats older times from a file name or a file date.");
    Require(CopyCaptureTimes.Merge(new[] { named, fileDate }).CopyId == "named", "A file name's time beats an older file date.");
    var day = Copy("day", new FileCaptureTime("2015-03-01", null, false, "date", "camera", "IPTC:DateCreated", false, null, null), cameraOrigin: false);
    var copied = Copy("copied", new FileCaptureTime("2016-01-02T10:00:00", 0, true, "datetime", "file_date", "filesystem:modified", false, null, null));
    Require(CopyCaptureTimes.Merge(new[] { copied, day }).CopyId == "day", "An embedded day without a time beats a later file date's moment.");
    var older = Copy("older", new FileCaptureTime("2014-02-02T09:00:00", 0, true, "datetime", "file_date", "filesystem:modified", false, null, null));
    Require(CopyCaptureTimes.Merge(new[] { older, day }).CopyId == "day", "An embedded day beats an older file date's moment on another day.");

    // A moment a weaker source gives on the embedded day tells the day's time.
    var dated = Copy("dated", new FileCaptureTime("2010-01-24", null, false, "date", "camera", "IPTC:DateCreated", false, null, null), cameraOrigin: false);
    var evening = Copy("evening", new FileCaptureTime("2010-01-24T18:28:49", null, false, "datetime", "file_name", "filename:compact_datetime", false, null, null));
    var later = Copy("later", new FileCaptureTime("2010-01-24T21:00:00", 0, true, "datetime", "file_date", "filesystem:modified", false, null, null));
    var merged = CopyCaptureTimes.Merge(new[] { dated, later, evening });
    Require(merged is { CopyId: "evening", Time.Local: "2010-01-24T18:28:49" }, "The oldest moment on the embedded day gives the photo its time of day.");
  }

  private static void SidecarAndOsxPhotosDatesAreNotCameraMomentsAndNeverPoisonPathTimeUnits()
  {
    foreach (var category in new[] { "osxphotos", "xmp_sidecar", "takeout", "apple_plist", "apple_aae", "exiftool_json", "aperture_library" })
    {
      Require(CaptureTimeSource.OfCategory(category) == CaptureTimeSource.Sidecar, $"Category '{category}' must classify as sidecar, not camera.");
    }

    foreach (var category in new[] { "exif", "composite", "makernotes", "quicktime", "xmp", "iptc", "video_thm_sidecar" })
    {
      Require(CaptureTimeSource.OfCategory(category) == CaptureTimeSource.Camera, $"Category '{category}' must classify as camera.");
    }

    var osxDecision = Resolve(Field("2023-05-01T10:00:00+02:00", "osxphotos:date", "osxphotos"));
    var osxTime = FileCaptureTimes.From(osxDecision, "2019/06/15/143000_IMG.jpg");
    Require(osxTime is { Source: CaptureTimeSource.Sidecar, IsCameraMoment: false, SourceKey: "osxphotos:date" }, $"Unchanged osxphotos:date must be Sidecar and not IsCameraMoment; got {osxTime}.");
    Require(PathTimes.CameraMoment(osxTime) is null, "Unchanged osxphotos:date must never supply a camera clock to PathTimes.");
    var mergeCopyTime = MinnexItemFusion.CopyTimeOf(osxTime);
    Require(mergeCopyTime is { Source: CopyTimeSource.Sidecar }, $"CopyTimeOf must map Sidecar to CopyTimeSource.Sidecar; got {mergeCopyTime}.");
    var copyValues = new FileCopyValues { FileCopyId = "c1", Origin = CopyOrigin.Camera, Time = mergeCopyTime };
    Require(!copyValues.HasCameraTime, "A copy with CopyTimeSource.Sidecar must not report HasCameraTime.");

    // A non-stamped sidecar date still beats a bulk rough-sort date during fusion.
    var fusedSidecar = new FusedCaptureTime("2023-05-01T10:00:00", 120, CapturePrecision.Datetime, CaptureTimeSource.Sidecar, "c1", MinnexItemFusion.SortKeyOf("2023-05-01T10:00:00", CapturePrecision.Datetime), null, null, null, null, null, false);
    Require(OwnEvidence.BeatsBulkDate(fusedSidecar, recordedMoment: false), "OwnEvidence.BeatsBulkDate must keep a sidecar datetime against a bulk rough-sort date.");
    var mergedSidecar = new MergedCaptureTime("c1", osxTime);
    var bulkSortIntent = new FusionIntent(null, new UserCaptureTime("rough", null, null, new RoughDate("year", 2020), "user", null, null, null, null, FromSort: true), false, null);
    var (effectiveAfterSort, _, _) = MinnexItemFusion.EffectiveTime(mergedSidecar, bulkSortIntent, Array.Empty<FusionLookAlike>(), recordedMoment: false);
    Require(effectiveAfterSort.Source == CaptureTimeSource.Sidecar && effectiveAfterSort.Local == "2023-05-01T10:00:00", $"Bulk rough-sort must not replace a sidecar date; got {effectiveAfterSort}.");

    var reading = PathTimes.Unchecked("/photos/2019/06/15/143000_IMG.jpg");
    var file = new DiscoveredFileRow("f1", "j1", null, "c1", "r1", "m1", "new", "/photos/2019/06/15/143000_IMG.jpg", "2019/06/15/143000_IMG.jpg", "/photos", 10, "2026-01-01T00:00:00Z", "jpg", "2026-01-01T00:00:00Z", "/photos/2019/06/15/143000_IMG.jpg", FileCopyRevisions.Active, "r1");
    var member = PathTimes.Member(file, reading, osxTime);
    Require(member is not null && member.DayClass is null && member.NameClass is null && member.TokenClass is null, "Sidecar/osxphotos dates must never populate path_time_members camera comparison classes.");

    // Multi-copy merge ranking: osxphotos:date_changed > camera > third-party sidecar > file_name > unchanged osxphotos > folder/file_date.
    var osxChanged = Copy("osx-changed", new FileCaptureTime("2020-01-02T03:04:05", 60, false, "datetime", CaptureTimeSource.Sidecar, "osxphotos:date_changed", false, null, null), cameraOrigin: false);
    var camera = Copy("camera", Camera("2021-01-02T03:04:05", null));
    var xmpSidecar = Copy("xmp", new FileCaptureTime("2022-01-02T03:04:05", null, false, "datetime", CaptureTimeSource.Sidecar, "XMP-exif:DateTimeOriginal", false, null, null), cameraOrigin: false);
    var fileName = Copy("name", new FileCaptureTime("2019-06-15T14:32:00", null, false, "datetime", CaptureTimeSource.FileName, "filename:compact_datetime", false, null, null), cameraOrigin: false);
    var osxUnchanged = Copy("osx-unchanged", new FileCaptureTime("2018-01-01T10:00:00", 60, false, "datetime", CaptureTimeSource.Sidecar, "osxphotos:date", false, null, null), cameraOrigin: false);
    var folder = Copy("folder", new FileCaptureTime("2017-05-01T00:00:00", null, false, "date", CaptureTimeSource.Folder, "folder:iso_day", false, null, null), cameraOrigin: false);
    Require(CopyCaptureTimes.Merge(new[] { camera, osxChanged }).CopyId == "osx-changed", "Explicit osxphotos:date_changed beats embedded camera time.");
    Require(CopyCaptureTimes.Merge(new[] { xmpSidecar, camera }).CopyId == "camera", "Embedded camera time beats sidecar time.");
    Require(CopyCaptureTimes.Merge(new[] { fileName, xmpSidecar }).CopyId == "xmp", "Third-party sidecar beats filename time.");
    Require(CopyCaptureTimes.Merge(new[] { osxUnchanged, fileName }).CopyId == "name", "Filename time beats unchanged osxphotos:date.");
    Require(CopyCaptureTimes.Merge(new[] { folder, osxUnchanged }).CopyId == "osx-unchanged", "Unchanged osxphotos:date beats folder date.");
  }

  private static FileCaptureTime Camera(string local, string? subsecond) =>
          new(local, 120, false, "datetime", "camera", "Composite:SubSecDateTimeOriginal", false, subsecond, null);

  private static CopyCaptureTime Copy(string id, FileCaptureTime time, bool cameraOrigin = true) => new(id, time, cameraOrigin, false);

  private static ResolutionDecision Resolve(params RawMetadataFieldRow[] fields) =>
          new MetadataResolutionEngine(() => TestNow).Resolve(fields, DefaultResolutionRules.All).Decisions["captured_at"];

  private static RawMetadataFieldRow Field(string value, string source, string category, string? raw = null) =>
          new(Guid.NewGuid().ToString("N"), "timestamp", value, "datetime", raw ?? value, source, category, "test", "photo.jpg", 0.8, "primary_file", 0);

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
