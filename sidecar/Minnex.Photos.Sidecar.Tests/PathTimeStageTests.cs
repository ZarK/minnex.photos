using System.Text;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

/// <summary>
/// Path dates through the resolve stage: leading times in day folders, the checks of folder groups
/// against the camera times of their own files, import folders as bounds, and files dated again
/// when a group's verdict changes. Every path and value is synthetic.
/// </summary>
internal static class PathTimeStageTests
{
  private const string JobId = "job_path_times";
  private static readonly JsonElement NoJobParams = JsonDocument.Parse("{}").RootElement.Clone();
  private static readonly DateTimeOffset Now = new(2026, 9, 29, 10, 0, 0, TimeSpan.Zero);

  public static void Run()
  {
    ASeriesWithoutCameraTimesGivesTimesAtLowCertainty();
    NamesOfDigitsOnlyCountTheSameWay();
    CameraTimesThatProveTheNamesDateTheFilesWithout();
    CameraTimesThatDisagreeGiveNoFileATime();
    DatesAndImpossibleNumbersGiveNoTime();
    AProvenGroupLeavesCountersCounters();
    TheOrderOfTheFilesDoesNotChangeTheResult();
    ThePlaceDayExampleFollowsTheRule();
    AnImportSessionIsABoundNeverACaptureDay();
    AFolderGroupOfImportDatesGivesBounds();
    AnAlbumGroupRaisesNoConflictOnceChecked();
    TwoDigitYearsNeedTheGroupsProof();
    AResetCameraClockLeavesTheFolderAndItsSeries();
    AMonthFirstFolderOfTimeNamesIsRead();
    ALifelogUploaderCopyIsReadInUtc();
    NamesThatShowSaveTimesBecomeBounds();
    NamesThatDisagreeWithCameraTimesAreNeverChosen();
    OlderPathRulesAreDerivedAgain();
  }

  /// <summary>Three leading times with camera names in a day folder, no camera times.</summary>
  private static void ASeriesWithoutCameraTimesGivesTimesAtLowCertainty()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var derivations = new EngineDerivationRequests();
    var files = new[] { "152300_P1000123.JPG", "153012_P1000124.JPG", "160145_P1000125.JPG" }
        .Select((name, index) => AddFile(database.Path, root, $"X/2007/08/03/{name}", $"s{index}", new Dictionary<string, object>()))
        .ToArray();
    Resolve(database.Path, derivations, files);
    Require(CapturedAt(database.Path, files[0]) == "2007-08-03T15:23:00" && CapturedAt(database.Path, files[1]) == "2007-08-03T15:30:12" && CapturedAt(database.Path, files[2]) == "2007-08-03T16:01:45", "A series of three leading times gives each file its time.");
    Require(SourceOf(database.Path, files[0]) == "folder:year_month_day_nested+filename_time", "The time comes from the day folder and the file name.");
    using var provenance = Provenance(database.Path, files[0]);
    var time = provenance.RootElement.GetProperty("leadingTime");
    Require(time.GetProperty("certainty").GetDouble() == 0.20 && time.GetProperty("decision").GetString() == "series" && time.GetProperty("shots").GetInt32() == 3, "The series time has low certainty and says why.");
    Require(time.GetProperty("pattern").GetString() == "leading-time" && time.GetProperty("clock").GetString() == PathDateClocks.Local, "The time names its layout and clock.");
    Require(provenance.RootElement.GetProperty("folder").GetProperty("pattern").GetString() == "nested-ymd" && provenance.RootElement.GetProperty("catalog").GetInt32() == PathDateCatalog.Version, "The provenance names the layout and the catalog version.");
  }

  /// <summary>Digits-only and separated names, lone files and paired shots.</summary>
  private static void NamesOfDigitsOnlyCountTheSameWay()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var derivations = new EngineDerivationRequests();
    var digits = new[] { "152300.jpg", "153012.jpg", "160145.jpg" }.Select((name, index) => AddFile(database.Path, root, $"a/2007/08/03/{name}", $"d{index}", Empty())).ToArray();
    var dotted = new[] { "15.23.00.jpg", "15.30.12.jpg", "16.01.45.jpg" }.Select((name, index) => AddFile(database.Path, root, $"b/2007/08/04/{name}", $"p{index}", Empty())).ToArray();
    var lone = AddFile(database.Path, root, "c/2007/08/05/152300.jpg", "lone", Empty());
    var pairs = new[] { "152300.JPG", "152300.RW2", "153012.JPG", "153012.RW2" }.Select((name, index) => AddFile(database.Path, root, $"d/2007/08/06/{name}", $"r{index}", Empty())).ToArray();
    Resolve(database.Path, derivations, digits.Concat(dotted).Append(lone).Concat(pairs).ToArray());
    Require(CapturedAt(database.Path, digits[1]) == "2007-08-03T15:30:12" && CapturedAt(database.Path, dotted[2]) == "2007-08-04T16:01:45", "Names of digits only, with or without separators, give their times in a series.");
    Require(CapturedAt(database.Path, lone) == "2007-08-05T00:00:00", "A lone name of digits gives the day only.");
    Require(CapturedAt(database.Path, pairs[0]) == "2007-08-06T00:00:00", "Two shots in RAW and JPEG are no series of three.");
  }

  /// <summary>Files whose camera times equal their names date the videos without one.</summary>
  private static void CameraTimesThatProveTheNamesDateTheFilesWithout()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var derivations = new EngineDerivationRequests();
    var (photos, videos) = ProvenFolder(database.Path, root, "X/2007/08/03");
    Resolve(database.Path, derivations, photos.Concat(videos).ToArray());
    var requested = derivations.Take(_ => false);
    Require(requested.Count == 1 && requested[0].MinnexItemIds.OrderBy(id => id, StringComparer.Ordinal).SequenceEqual(videos.Select(video => video.MinnexItemId).OrderBy(id => id, StringComparer.Ordinal)), $"Proof of the names asks for the videos resolved before it again; got {Describe(requested)}.");
    ResolveRequested(database.Path, derivations, requested[0].MinnexItemIds);
    Require(CapturedAt(database.Path, videos[0]) == "2007-08-03T16:15:00" && CapturedAt(database.Path, videos[1]) == "2007-08-03T17:00:00", "The videos take their name times.");
    using var provenance = Provenance(database.Path, videos[0]);
    Require(provenance.RootElement.GetProperty("leadingTime").GetProperty("certainty").GetDouble() == PathTimes.ProvenCertainty && provenance.RootElement.GetProperty("leadingTime").GetProperty("verdict").GetString() == PathTimeVerdicts.Proven, "A time the group's camera times prove has the highest certainty.");
    Require(derivations.Take(_ => false).Count == 0, "Dated again, nothing is asked again.");
  }

  /// <summary>Valid times that disagree with the files' camera times are counters.</summary>
  private static void CameraTimesThatDisagreeGiveNoFileATime()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var derivations = new EngineDerivationRequests();
    var names = new[] { "101530", "112004", "123311", "134502", "140159" };
    var withCamera = names.Select((name, index) => AddFile(database.Path, root, $"X/2004/05/06/{name}.jpg", $"c{index}", Camera("Acme", "Count 1", $"2004:05:06 0{index}:17:{10 + index}"))).ToArray();
    var without = new[] { "150517", "162233" }.Select((name, index) => AddFile(database.Path, root, $"X/2004/05/06/{name}.jpg", $"n{index}", Empty())).ToArray();
    Resolve(database.Path, derivations, withCamera.Concat(without).ToArray());
    var requested = derivations.Take(_ => false);
    Require(requested.Count == 1, $"Refuted numbers ask for the files that took a time; got {Describe(requested)}.");
    ResolveRequested(database.Path, derivations, requested[0].MinnexItemIds);
    Require(without.All(file => CapturedAt(database.Path, file) == "2004-05-06T00:00:00"), "No file of a group whose numbers disagree with its camera times gets a time.");
    Require(ThumbnailTestSupport.Scalar<string>(database.Path, "SELECT token_verdict FROM path_time_units WHERE token_compared = 5;") == PathTimeVerdicts.Refuted, "The group's numbers are refuted.");
  }

  /// <summary>A group whose camera times prove its numbers never makes counters in another of its folders times.</summary>
  private static void AProvenGroupLeavesCountersCounters()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var derivations = new EngineDerivationRequests();
    var (photos, videos) = ProvenFolder(database.Path, root, "X/2007/08/03");
    var steps = new[] { "100001.jpg", "100002.jpg", "100003.jpg" }.Select((name, index) => AddFile(database.Path, root, $"X/2007/08/04/{name}", $"k{index}", Empty())).ToArray();
    var frames = new[] { "000058.png", "000059.png", "000060.png" }.Select((name, index) => AddFile(database.Path, root, $"X/2007/08/05/{name}", $"f{index}", Empty())).ToArray();
    var lone = AddFile(database.Path, root, "X/2007/08/06/121500_z.mov", "lone", Empty());
    Resolve(database.Path, derivations, photos.Concat(videos).Concat(steps).Concat(frames).Append(lone).ToArray());
    ResolveRequested(database.Path, derivations, derivations.Take(_ => false).SelectMany(entry => entry.MinnexItemIds).ToArray());
    Require(CapturedAt(database.Path, videos[0]) == "2007-08-03T16:15:00" && CapturedAt(database.Path, lone) == "2007-08-06T12:15:00", "The proven group gives its videos and a lone file their times.");
    Require(steps.All(file => CapturedAt(database.Path, file) == "2007-08-04T00:00:00"), "Numbers that step by one stay counters in a proven group.");
    Require(frames.All(file => CapturedAt(database.Path, file) == "2007-08-05T00:00:00"), "A folder with a number that cannot be a time stays counters in a proven group.");
  }

  /// <summary>Numbers that are the folder's date written short, and a group with an impossible number, give no time.</summary>
  private static void DatesAndImpossibleNumbersGiveNoTime()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var derivations = new EngineDerivationRequests();
    var dated = new[] { "030214_a.jpg", "101500_b.jpg", "123311_c.jpg", "150517_d.jpg" }.Select((name, index) => AddFile(database.Path, root, $"D/2003/02/14/{name}", $"y{index}", Empty())).ToArray();
    var series = new[] { "152300_a.jpg", "153012_b.jpg", "160145_c.jpg" }.Select((name, index) => AddFile(database.Path, root, $"V/2007/08/03/{name}", $"s{index}", Empty())).ToArray();
    var impossible = AddFile(database.Path, root, "V/2007/08/04/256100_x.jpg", "x", Empty());
    Resolve(database.Path, derivations, dated.Concat(series).Append(impossible).ToArray());
    ResolveRequested(database.Path, derivations, derivations.Take(_ => false).SelectMany(entry => entry.MinnexItemIds).ToArray());
    Require(dated.All(file => CapturedAt(database.Path, file) == "2003-02-14T00:00:00"), "A folder whose numbers include its own date written short gives the day only.");
    Require(series.All(file => CapturedAt(database.Path, file) == "2007-08-03T00:00:00"), "A number that cannot be a time anywhere in the group makes the other folders' numbers counters too.");
    Require(ThumbnailTestSupport.Scalar<string>(database.Path, "SELECT token_verdict FROM path_time_units WHERE invalid_tokens = 1;") == PathTimeVerdicts.Veto, "The group's numbers are vetoed.");
  }

  /// <summary>The proven folder fed in reverse, one file per batch, ends with the same dates.</summary>
  private static void TheOrderOfTheFilesDoesNotChangeTheResult()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var derivations = new EngineDerivationRequests();
    var (photos, videos) = ProvenFolder(database.Path, root, "Y/2007/08/03");
    foreach (var file in photos.Concat(videos).Reverse())
    {
      Resolve(database.Path, derivations, file);
    }

    var requested = derivations.Take(_ => false);
    Require(requested.Count >= 1 && videos.All(video => requested.SelectMany(entry => entry.MinnexItemIds).Contains(video.MinnexItemId)), $"The files resolved before the proof are asked for again; got {Describe(requested)}.");
    ResolveRequested(database.Path, derivations, requested.SelectMany(entry => entry.MinnexItemIds).Distinct(StringComparer.Ordinal).ToArray());
    Require(CapturedAt(database.Path, videos[0]) == "2007-08-03T16:15:00" && CapturedAt(database.Path, videos[1]) == "2007-08-03T17:00:00" && CapturedAt(database.Path, photos[0]) == "2007-08-03T15:23:00", "The dates are the same in any order.");
    using var provenance = Provenance(database.Path, videos[1]);
    Require(provenance.RootElement.GetProperty("leadingTime").GetProperty("certainty").GetDouble() == PathTimes.ProvenCertainty, "And so is their certainty.");
  }

  /// <summary>The example the rule is written with: /images/&lt;place&gt;/2007/08/03/152300_img1234.png.</summary>
  private static void ThePlaceDayExampleFollowsTheRule()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var derivations = new EngineDerivationRequests();
    var confirmed = new[]
    {
      AddFile(database.Path, root, "images/place/2007/08/03/101500_img1230.jpg", "c0", Camera("Acme", "Snap 1", "2007:08:03 10:15:00")),
      AddFile(database.Path, root, "images/place/2007/08/03/121314_img1231.jpg", "c1", Camera("Acme", "Snap 1", "2007:08:03 12:13:15")),
      AddFile(database.Path, root, "images/place/2007/08/03/152300_img1234.png", "c2", Empty()),
    };
    var lone = AddFile(database.Path, root, "images/other/2007/08/03/152300_img1234.png", "lone", Empty());
    Resolve(database.Path, derivations, confirmed.Append(lone).ToArray());
    ResolveRequested(database.Path, derivations, derivations.Take(_ => false).SelectMany(entry => entry.MinnexItemIds).ToArray());
    Require(CapturedAt(database.Path, confirmed[2]) == "2007-08-03T15:23:00", "In a series its camera times confirm, the PNG takes 15:23:00.");
    Require(CapturedAt(database.Path, lone) == "2007-08-03T00:00:00", "Alone, the same name gives the day only.");
  }

  /// <summary>An Apple Photos import session is a bound.</summary>
  private static void AnImportSessionIsABoundNeverACaptureDay()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var derivations = new EngineDerivationRequests();
    const string session = "Lib.photoslibrary/Masters/2016/05/12/20160512-101530";
    var late = AddFile(database.Path, root, $"{session}/IMG_1234.JPG", "late", Empty(), modified: new DateTimeOffset(2016, 6, 1, 9, 0, 0, TimeSpan.Zero));
    var early = AddFile(database.Path, root, $"{session}/IMG_1235.JPG", "early", Empty(), modified: new DateTimeOffset(2016, 5, 10, 8, 0, 0, TimeSpan.Zero));
    var camera = AddFile(database.Path, root, $"{session}/IMG_1236.JPG", "camera", Camera("Acme", "Snap 1", "2015:07:01 10:00:00"));
    Resolve(database.Path, derivations, late, early, camera);
    Require(CapturedAt(database.Path, late) is null, "A file time after the import session is a copy time: no capture time.");
    using (var provenance = Provenance(database.Path, late))
    {
      var folder = provenance.RootElement.GetProperty("folder");
      Require(folder.GetProperty("use").GetString() == "bound" && folder.GetProperty("onOrBefore").GetString() == "2016-05-13T00:15:30", "The photo was taken on or before the session time plus the zone margin.");
    }

    Require(CapturedAt(database.Path, early) == "2016-05-10T08:00:00Z", "A file time before the session is kept.");
    Require(CapturedAt(database.Path, camera) == "2015-07-01T10:00:00" && ThumbnailTestSupport.Scalar<long>(database.Path, $"SELECT conflict_count FROM file_copy_provenance WHERE revision_id = '{camera.RevisionId}';") == 0, "The camera time wins, and the session raises no conflict.");
  }

  /// <summary>A group whose camera times are all before its folder dates is an import.</summary>
  private static void AFolderGroupOfImportDatesGivesBounds()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var derivations = new EngineDerivationRequests();
    var cameras = Enumerable.Range(0, 6)
        .Select(index => AddFile(database.Path, root, $"imports/2012-06-{20 + index}/IMG_000{index}.JPG", $"i{index}", Camera("Acme", "Snap 1", $"2012:05:{10 + index} 12:00:00")))
        .ToArray();
    var exifLess = AddFile(database.Path, root, "imports/2012-06-25/clip.mov", "clip", Empty(), modified: new DateTimeOffset(2013, 1, 1, 0, 0, 0, TimeSpan.Zero));
    Resolve(database.Path, derivations, cameras.Append(exifLess).ToArray());
    ResolveRequested(database.Path, derivations, derivations.Take(_ => false).SelectMany(entry => entry.MinnexItemIds).ToArray());
    Require(ThumbnailTestSupport.Scalar<string>(database.Path, "SELECT day_verdict FROM path_time_units WHERE compared = 6;") == PathTimeVerdicts.Import, "Folders dated after all their camera times are an import group.");
    Require(CapturedAt(database.Path, exifLess) is null, "A file there gets no capture day, and its later file time is no capture time either.");
    Require(cameras.All(file => ThumbnailTestSupport.Scalar<long>(database.Path, $"SELECT conflict_count FROM file_copy_provenance WHERE revision_id = '{file.RevisionId}';") == 0), "Import dates raise no conflict once the group is checked.");
  }

  /// <summary>a group of folders dated before their photos keeps its dates out of conflicts.</summary>
  private static void AnAlbumGroupRaisesNoConflictOnceChecked()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var derivations = new EngineDerivationRequests();
    var files = Enumerable.Range(0, 5)
        .Select(index => AddFile(database.Path, root, $"albums/2012-06-0{1 + index} Summer/IMG_000{index}.JPG", $"a{index}", Camera("Acme", "Snap 1", $"2012:06:{15 + index} 12:00:00")))
        .ToArray();
    Resolve(database.Path, derivations, files);
    Require(files.All(file => ThumbnailTestSupport.Scalar<long>(database.Path, $"SELECT conflict_count FROM file_copy_provenance WHERE revision_id = '{file.RevisionId}';") == 1), "Before the check, a folder days away from the camera time is a conflict.");
    var requested = derivations.Take(_ => false);
    Require(requested.Count == 1 && requested[0].MinnexItemIds.Count == 5, $"The album verdict asks for the files again; got {Describe(requested)}.");
    ResolveRequested(database.Path, derivations, requested[0].MinnexItemIds);
    Require(files.All(file => ThumbnailTestSupport.Scalar<long>(database.Path, $"SELECT conflict_count FROM file_copy_provenance WHERE revision_id = '{file.RevisionId}';") == 0), "Checked as an album group, its dates raise no conflict.");
    Require(files.All(file => CapturedAt(database.Path, file)!.StartsWith("2012-06-1", StringComparison.Ordinal)), "The camera times stay.");
  }

  /// <summary>YY/MM/DD folders give a day only when the group's camera times prove it.</summary>
  private static void TwoDigitYearsNeedTheGroupsProof()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var derivations = new EngineDerivationRequests();
    var alone = AddFile(database.Path, root, "alone/07/08/03/IMG_0001.JPG", "alone", Empty(), modified: new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
    var proven = Enumerable.Range(0, 5).Select(index => AddFile(database.Path, root, $"cam/07/08/0{3 + (index % 2)}/IMG_010{index}.JPG", $"t{index}", Camera("Acme", "Snap 1", $"2007:08:0{3 + (index % 2)} 1{index}:00:00"))).ToArray();
    var exifLess = AddFile(database.Path, root, "cam/07/08/03/clip.mov", "clip", Empty(), modified: new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
    Resolve(database.Path, derivations, proven.Append(exifLess).Append(alone).ToArray());
    ResolveRequested(database.Path, derivations, derivations.Take(_ => false).SelectMany(entry => entry.MinnexItemIds).ToArray());
    Require(CapturedAt(database.Path, alone) == "2020-01-01T00:00:00Z", "Two-digit folders alone give nothing.");
    Require(CapturedAt(database.Path, exifLess) == "2007-08-03T00:00:00", "With five camera times on their days, the group proves them.");
  }

  /// <summary>a reset camera clock in a checked capture group.</summary>
  private static void AResetCameraClockLeavesTheFolderAndItsSeries()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var derivations = new EngineDerivationRequests();
    var checkedFiles = Enumerable.Range(0, 5).Select(index => AddFile(database.Path, root, $"X/2007/08/03/IMG_000{index}.JPG", $"k{index}", Camera("Acme", "Snap 1", $"2007:08:03 0{index}:30:00"))).ToArray();
    var reset = new[] { "152300_a.jpg", "153012_b.jpg", "160145_c.jpg" }.Select((name, index) => AddFile(database.Path, root, $"X/2007/08/03/{name}", $"z{index}", Camera("Acme", "Old 1", "2001:01:01 00:00:05"))).ToArray();
    Resolve(database.Path, derivations, checkedFiles.Concat(reset).ToArray());
    ResolveRequested(database.Path, derivations, derivations.Take(_ => false).SelectMany(entry => entry.MinnexItemIds).ToArray());
    Require(ThumbnailTestSupport.Scalar<string>(database.Path, "SELECT day_verdict FROM path_time_units WHERE compared = 5;") == PathTimeVerdicts.Capture, "The group's camera times make its folders capture days.");
    Require(CapturedAt(database.Path, reset[1]) == "2007-08-03T15:30:12", "A reset camera clock is no camera time: the folder day wins, and the series gives the time.");
  }

  /// <summary>an SD Viewer copy, MMDDYYYY\HHMMSS.</summary>
  private static void AMonthFirstFolderOfTimeNamesIsRead()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var derivations = new EngineDerivationRequests();
    var files = new[] { "123456.JPG", "123510.JPG", "124001.JPG" }.Select((name, index) => AddFile(database.Path, root, $"X/10302002/{name}", $"v{index}", Empty())).ToArray();
    var unset = AddFile(database.Path, root, "X/000000/123456.JPG", "unset", Empty(), modified: new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
    Resolve(database.Path, derivations, files.Append(unset).ToArray());
    Require(CapturedAt(database.Path, files[0]) == "2002-10-30T12:34:56" && CapturedAt(database.Path, files[2]) == "2002-10-30T12:40:01", "The month-first folder and the time names date the copy.");
    Require(CapturedAt(database.Path, unset) == "2020-01-01T00:00:00Z", "A folder of an unset camera clock gives nothing.");
  }

  /// <summary>a lifelogging uploader's copy, YYYY/MM/DD/HHMMSS.jpg with meta/, in UTC.</summary>
  private static void ALifelogUploaderCopyIsReadInUtc()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var derivations = new EngineDerivationRequests();
    var file = LibraryTestRecords.AddFile(database.Path, JobId, root, "X/2014/07/20/005655.jpg", "lifelog");
    StoreEvidenceWithLifelogMeta(database.Path, file);
    Resolve(database.Path, derivations, file);
    Require(CapturedAt(database.Path, file) == "2014-07-20T00:56:55Z" && SourceOf(database.Path, file) == "filename:lifelog_utc", $"The uploader's name and day folders give the UTC time; got {CapturedAt(database.Path, file)} from {SourceOf(database.Path, file)}.");
  }

  /// <summary>A name group whose names come a day after their camera times holds save times: bounds.</summary>
  private static void NamesThatShowSaveTimesBecomeBounds()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var derivations = new EngineDerivationRequests();
    var saved = Enumerable.Range(0, 5)
        .Select(index => AddFile(database.Path, root, $"Saved/IMG_20190616_1{index}3000.jpg", $"e{index}", Camera("Acme", "Snap 1", $"2019:06:15 1{index}:30:00")))
        .ToArray();
    var exifLess = AddFile(database.Path, root, "Saved/IMG_20190616_183000.jpg", "late", Empty(), modified: new DateTimeOffset(2019, 6, 16, 10, 0, 0, TimeSpan.Zero));
    Resolve(database.Path, derivations, saved.Append(exifLess).ToArray());
    Require(CapturedAt(database.Path, exifLess) == "2019-06-16T18:30:00", "Before the check, the name is a capture time.");
    ResolveRequested(database.Path, derivations, derivations.Take(_ => false).SelectMany(entry => entry.MinnexItemIds).ToArray());
    Require(ThumbnailTestSupport.Scalar<string>(database.Path, "SELECT name_verdict FROM path_time_units WHERE compared = 5 AND unit_key LIKE 'n:%';") == PathTimeVerdicts.Event, "Names a day after their camera times are event times.");
    Require(CapturedAt(database.Path, exifLess) == "2019-06-16T10:00:00Z", "Then the name is a bound, and the file time before it is kept.");
  }

  /// <summary>A name group whose names fall days before their camera times is refuted: its names are never chosen.</summary>
  private static void NamesThatDisagreeWithCameraTimesAreNeverChosen()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var derivations = new EngineDerivationRequests();
    var early = Enumerable.Range(0, 5)
        .Select(index => AddFile(database.Path, root, $"Renamed/2013060{1 + index}_140322.jpg", $"r{index}", Camera("Acme", "Snap 1", $"2013:06:{11 + index} 14:03:22")))
        .ToArray();
    var exifLess = AddFile(database.Path, root, "Renamed/20130609_140322.jpg", "n", Empty(), modified: new DateTimeOffset(2014, 1, 1, 0, 0, 0, TimeSpan.Zero));
    Resolve(database.Path, derivations, early.Append(exifLess).ToArray());
    Require(CapturedAt(database.Path, exifLess) == "2013-06-09T14:03:22", "Before the check, the name is a capture time.");
    ResolveRequested(database.Path, derivations, derivations.Take(_ => false).SelectMany(entry => entry.MinnexItemIds).ToArray());
    Require(ThumbnailTestSupport.Scalar<string>(database.Path, "SELECT name_verdict FROM path_time_units WHERE compared = 5 AND unit_key LIKE 'n:%';") == PathTimeVerdicts.Refuted, "Names days before their camera times are refuted.");
    Require(CapturedAt(database.Path, exifLess) == "2014-01-01T00:00:00Z", "Then the name is never chosen; the file time dates the file.");
    using var provenance = Provenance(database.Path, exifLess);
    Require(provenance.RootElement.GetProperty("name").GetProperty("use").GetString() == "refuted", "The provenance says the name was refuted.");
    Require(early.All(file => CapturedAt(database.Path, file)!.StartsWith("2013-06-1", StringComparison.Ordinal)), "The camera times stay.");
  }

  /// <summary>Items resolved under older path rules, or before the path groups were kept, are dated again.</summary>
  private static void OlderPathRulesAreDerivedAgain()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var derivations = new EngineDerivationRequests();
    var files = new[]
    {
      AddFile(database.Path, root, "old/2007/08/03/IMG_0001.JPG", "o0", Empty()),
      AddFile(database.Path, root, "old/2007/08/03/IMG_0002.JPG", "o1", Empty()),
      AddFile(database.Path, root, "old/plain/IMG_0003.JPG", "o2", Camera("Acme", "Snap 1", "2019:06:15 15:23:00")),
    };
    Resolve(database.Path, derivations, files);
    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      Require(PathTimeStore.OfOtherVersions(connection).Count == 0, "A library resolved by the current rules asks for nothing.");
    }

    ThumbnailTestSupport.Execute(database.Path, $"UPDATE path_time_members SET catalog_version = 0 WHERE revision_id = '{files[0].RevisionId}';");
    ThumbnailTestSupport.Execute(database.Path, $"DELETE FROM path_time_members WHERE revision_id = '{files[1].RevisionId}';");
    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      Require(PathTimeStore.OfOtherVersions(connection).SequenceEqual(new[] { files[0].MinnexItemId, files[1].MinnexItemId }.OrderBy(id => id, StringComparer.Ordinal)), "A member of an older catalog, and a folder date without a member, are dated again.");
      Require(CameraQuirkVersions.RequestStale(connection, derivations).NameTimes == 2, "The startup check asks for them.");
    }

    Resolve(database.Path, derivations, files[0], files[1]);
    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      Require(PathTimeStore.OfOtherVersions(connection).Count == 0, "Dated again, nothing follows older rules.");
    }
  }

  // ------------------------------------------------------------ support

  /// <summary>Three photos whose camera times equal their names, and two videos without camera times.</summary>
  private static (DiscoveredFileRow[] Photos, DiscoveredFileRow[] Videos) ProvenFolder(string databasePath, string root, string folder)
  {
    var photos = new[]
    {
      AddFile(databasePath, root, $"{folder}/152300_a.jpg", "a", Camera("Acme", "Snap 1", "2007:08:03 15:23:00")),
      AddFile(databasePath, root, $"{folder}/153012_b.jpg", "b", Camera("Acme", "Snap 1", "2007:08:03 15:30:12")),
      AddFile(databasePath, root, $"{folder}/160145_c.jpg", "c", Camera("Acme", "Snap 1", "2007:08:03 16:01:45")),
    };
    var videos = new[]
    {
      AddFile(databasePath, root, $"{folder}/161500_d.mov", "d", Empty()),
      AddFile(databasePath, root, $"{folder}/170000_e.mov", "e", Empty()),
    };
    return (photos, videos);
  }

  private static Dictionary<string, object> Empty() => new() { ["File:FileType"] = "JPEG" };

  private static Dictionary<string, object> Camera(string make, string model, string taken) =>
      new() { ["File:FileType"] = "JPEG", ["IFD0:Make"] = make, ["IFD0:Model"] = model, ["ExifIFD:DateTimeOriginal"] = taken };

  private static DiscoveredFileRow AddFile(string databasePath, string root, string relativePath, string key, Dictionary<string, object> exiftool, DateTimeOffset? modified = null)
  {
    var file = LibraryTestRecords.AddFile(databasePath, JobId, root, relativePath, key, modified: modified);
    EvidenceTestSupport.StoreEvidence(databasePath, file, exiftool);
    return file;
  }

  /// <summary>Stores evidence with the uploader's meta file detected beside the photo.</summary>
  private static void StoreEvidenceWithLifelogMeta(string databasePath, DiscoveredFileRow file)
  {
    var folder = Path.GetDirectoryName(file.DiscoveredFilePath) ?? string.Empty;
    var meta = new CapturedSidecar(
        new DetectedSidecarCandidate(Path.Combine(folder, "meta", Path.GetFileNameWithoutExtension(file.DiscoveredFilePath) + ".json"), MetadataSidecarDetector.LifelogMetaSidecarType, SidecarForm.MetaFolder),
        "detected",
        null,
        null);
    var document = MetadataEvidenceBuilder.Build(
        file.DiscoveredFilePath,
        new Dictionary<string, string>(StringComparer.Ordinal) { [MetadataEvidenceBuilder.ExiftoolTool] = "13.59-test" },
        JsonDocument.Parse("""{"File:FileType":"JPEG"}""").RootElement.Clone(),
        null,
        new[] { meta },
        null,
        Array.Empty<EvidenceNote>());
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var transaction = connection.BeginTransaction(deferred: false);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    MetadataEvidenceStore.Upsert(command, file.RevisionId, EvidenceTestSupport.ExtractionJobId, EvidenceTestSupport.ExtractedAt, Encoding.UTF8.GetString(MetadataEvidenceBuilder.Serialize(document)));
    transaction.Commit();
  }

  private static void Resolve(string databasePath, EngineDerivationRequests derivations, params DiscoveredFileRow[] files)
  {
    ThumbnailTestSupport.Execute(databasePath, $"INSERT OR IGNORE INTO job_subtasks (id, job_id, stage_id, display_name, created_at) VALUES ('subtask_resolve', '{JobId}', 'resolve_metadata', 'Resolve Metadata', '2026-09-29T09:00:00.000Z');");
    var executor = new ResolveMetadataStageExecutor(databasePath, () => Now) { Derivations = derivations };
    PipelineEngineTestSupport.RunLaneBatch(executor, databasePath, JobId, "subtask_resolve", PipelineReferenceStages.ResolveMetadataStageId, files.Select((file, index) => new PipelineWorkItem(file.DiscoveredFileId, index, null, file.DiscoveredFileId, file.MinnexItemId)).ToList(), NoJobParams);
  }

  /// <summary>Resolves the minnex items a derivation asked for, seeded by minnex item as the derivation job seeds them.</summary>
  private static void ResolveRequested(string databasePath, EngineDerivationRequests derivations, IReadOnlyList<string> minnexItemIds)
  {
    if (minnexItemIds.Count == 0)
    {
      return;
    }

    ThumbnailTestSupport.Execute(databasePath, $"INSERT OR IGNORE INTO job_subtasks (id, job_id, stage_id, display_name, created_at) VALUES ('subtask_resolve', '{JobId}', 'resolve_metadata', 'Resolve Metadata', '2026-09-29T09:00:00.000Z');");
    var executor = new ResolveMetadataStageExecutor(databasePath, () => Now) { Derivations = derivations };
    var items = minnexItemIds.Select((id, index) => new PipelineWorkItem($"seed_{id}", index, null, null, id)).ToList();
    PipelineEngineTestSupport.RunLaneBatch(executor, databasePath, JobId, "subtask_resolve", PipelineReferenceStages.ResolveMetadataStageId, items, NoJobParams);
  }

  private static string? CapturedAt(string databasePath, DiscoveredFileRow file) =>
      ThumbnailTestSupport.ScalarOrNull(databasePath, $"SELECT captured_at FROM file_copy_resolutions WHERE revision_id = '{file.RevisionId}';") as string;

  private static string? SourceOf(string databasePath, DiscoveredFileRow file) =>
      ThumbnailTestSupport.ScalarOrNull(databasePath, $"SELECT source_key FROM file_copy_capture_times WHERE revision_id = '{file.RevisionId}';") as string;

  private static JsonDocument Provenance(string databasePath, DiscoveredFileRow file) =>
      JsonDocument.Parse(ThumbnailTestSupport.Scalar<string>(databasePath, $"SELECT provenance FROM path_time_members WHERE revision_id = '{file.RevisionId}';"));

  private static string Describe(IReadOnlyList<EngineRequestBatch> requested) =>
      string.Join("; ", requested.Select(entry => $"{entry.Derivation}: {string.Join(", ", entry.MinnexItemIds)}"));

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
