using System.Text.Json;
using Minnex.Photos.Sidecar;

/// <summary>Frame signals from recorded fixtures and from records shaped like numeric exiftool output.</summary>
internal static class FrameSignalTests
{
  public static void Run(string repoRoot)
  {
    ReadsCountersSerialsAndMomentsOfRecordedFiles(repoRoot);
    StandInTimesAreNoMoment();
    MomentsFallBackToARecordedCaptureTime();
    CountersAndContentIdsTellFramesApart();
  }

  private static void ReadsCountersSerialsAndMomentsOfRecordedFiles(string repoRoot)
  {
    var nef = Read(Fixture(repoRoot, "raw_pixls_nef_d2h"));
    Require(nef is { Moment: { Second: "2005-09-24T13:23:28", Fraction: "21" }, Counters.ShutterCount: "4350", Serial: "PKG673730821349", Model: "NIKON D2H" }, $"A Nikon keeps its shutter count, serial and fraction; got {FrameSignalReader.Serialize(nef)}.");

    var arw = Read(Fixture(repoRoot, "raw_pixls_arw_ilce_7s"));
    Require(arw is { Moment: { Second: "2017-07-13T16:58:28", Fraction: null }, Counters.ShutterCount: "16702", Serial: "232 254 3 11" }, $"A Sony keeps its maker-note shutter count and internal serial; got {FrameSignalReader.Serialize(arw)}.");

    var cr2 = Read(Fixture(repoRoot, "raw_pixls_cr2_eos_40d_sraw"));
    Require(cr2 is { Moment.Fraction: "02", Counters.FileNumber: "1000154", Serial: "1430709769" }, $"A Canon keeps its file number and serial; got {FrameSignalReader.Serialize(cr2)}.");

    var cr3 = Read(Fixture(repoRoot, "raw_pixls_cr3_eos_r6_craw"));
    Require(cr3 is { Moment.Fraction: "92", Counters.ShutterCount: "397", Serial: "093022004357" }, $"A CR3 keeps the shutter count of its maker-note track; got {FrameSignalReader.Serialize(cr3)}.");

    var dcr = Read(Fixture(repoRoot, "raw_pixls_dcr_dcs760c"));
    Require(dcr is { Counters.ImageNumber: "37188", Moment.Second: "2017-04-14T12:34:50" }, $"A Kodak keeps its image number and IFD0 date; got {FrameSignalReader.Serialize(dcr)}.");

    var dng = Read(Fixture(repoRoot, "raw_pixls_dng_iphone_12_pro"));
    Require(dng is { Moment: { Second: "2020-12-29T14:24:45", Fraction: "700" }, ContentId: null, BurstId: null }, $"An iPhone DNG keeps its fraction; got {FrameSignalReader.Serialize(dng)}.");
  }

  private static void StandInTimesAreNoMoment()
  {
    Require(Read(Tags(new() { ["ExifIFD:DateTimeOriginal"] = "2014:07:12 16:00:00" })).Moment is null, "16:00:00 without a fraction is no moment.");
    Require(Read(Tags(new() { ["ExifIFD:DateTimeOriginal"] = "2014:07:12 00:00:00", ["ExifIFD:SubSecTimeOriginal"] = "00" })).Moment is null, "Midnight with a fraction of zeros is no moment.");
    Require(Read(Tags(new() { ["ExifIFD:DateTimeOriginal"] = "2014:07:12 16:00:00", ["ExifIFD:SubSecTimeOriginal"] = 777 })).Moment is null, "16:00:00.777 is no moment.");
    Require(Read(Tags(new() { ["ExifIFD:DateTimeOriginal"] = "2014:07:12 16:00:00", ["ExifIFD:SubSecTimeOriginal"] = "34" })).Moment is { Second: "2014-07-12T16:00:00", Fraction: "34" }, "16:00:00 with a real fraction is a moment.");
    Require(Read(Tags(new() { ["ExifIFD:DateTimeOriginal"] = "0000:00:00 00:00:00" })).Moment is null, "An empty date is no moment.");
  }

  private static void MomentsFallBackToARecordedCaptureTime()
  {
    var video = new FileCaptureTime("2019-05-04T12:03:22", 0, true, "datetime", "camera", "QuickTime:CreateDate", false, null, null);
    Require(FrameSignalReader.Read(Tags(new()), video, cameraFile: true, null).Moment is { Second: "2019-05-04T12:03:22" }, "A camera file without DateTimeOriginal takes its recorded capture time.");
    Require(FrameSignalReader.Read(Tags(new()), video, cameraFile: false, null).Moment is null, "A file that is not from a camera does not.");
    var named = video with { Source = "file_name" };
    Require(FrameSignalReader.Read(Tags(new()), named, cameraFile: true, null).Moment is null, "A file-name time is no recorded moment.");
    var standIn = video with { StandIn = true, Precision = "date", Local = "2019-05-04" };
    Require(FrameSignalReader.Read(Tags(new()), standIn, cameraFile: true, null).Moment is null, "A stand-in is no recorded moment.");
  }

  private static void CountersAndContentIdsTellFramesApart()
  {
    FrameSignals Signals(string? model, string? image = null, string? shutter = null, string? content = null) =>
            new(null, new FrameCounters(image, null, shutter), content, null, null, model, null);
    Require(Signals("D90", shutter: "100").CountersDiffer(Signals("D90", shutter: "101")), "The same model with other shutter counts are other frames.");
    Require(!Signals("D90", shutter: "100").CountersDiffer(Signals("D300", shutter: "101")), "Counters of different models say nothing.");
    Require(!Signals("D90", shutter: "100").CountersDiffer(Signals("D90")), "A missing counter says nothing.");
    Require(Signals("iPhone 13", content: "A").CountersDiffer(Signals("iPhone 12", content: "B")), "Different content identifiers are other frames, whatever the model.");

    var apple = Read(Tags(new() { ["Apple:BurstUUID"] = "5C1B-BURST", ["Apple:ContentIdentifier"] = "F00D-LIVE", ["IFD0:Model"] = "iPhone 13" }));
    Require(apple is { BurstId: "5C1B-BURST", ContentId: "F00D-LIVE", Model: "iPhone 13" }, "Apple's burst and content identifiers are read from the maker notes.");
    var clip = Read(Tags(new() { ["Keys:ContentIdentifier"] = "F00D-LIVE" }));
    Require(clip.ContentId == "F00D-LIVE", "A Live Photo clip's content identifier is read from its keys.");
    var imageNumber = Read(Tags(new() { ["XMP-aux:ImageNumber"] = 26154, ["IFD0:ImageNumber"] = 12 }));
    Require(imageNumber.Counters.ImageNumber == "12", "A main EXIF value wins over the same tag in XMP.");
  }

  private static FrameSignals Read(JsonElement exiftool) => FrameSignalReader.Read(exiftool, null, cameraFile: true, null);

  private static JsonElement Fixture(string repoRoot, string itemPrefix)
  {
    var path = Directory.EnumerateFiles(Path.Combine(repoRoot, "testdata", "fixtures", "exiftool"), itemPrefix + ".*.json").Single();
    using var fixture = JsonDocument.Parse(File.ReadAllText(path));
    return ExiftoolKeys.Primary(fixture.RootElement.GetProperty("parsed_json")[0].Clone());
  }

  private static JsonElement Tags(Dictionary<string, object> tags)
  {
    using var document = JsonDocument.Parse(JsonSerializer.Serialize(tags));
    return document.RootElement.Clone();
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
