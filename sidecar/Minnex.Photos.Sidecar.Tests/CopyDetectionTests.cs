using Minnex.Photos.Sidecar;

internal static class CopyDetectionTests
{
  public static void Run()
  {
    FindsImportMomentCandidates();
    FindsSmallerCopiesAndLookAlikes();
    FindsNearDhashesThroughTheIndex();
    FindsTurnedCopiesThroughTurnedDhashes();
    CandidatesSkipPairsAlreadyOneItem();
    SameBytesJoinWhateverElseIsSaid();
    DifferentFractionsInOneSecondJoinOnTheirPixels();
    DifferingCountersJoinOnMatchingPixels();
    DifferingContentIdentifiersJoinOnMatchingPixels();
    DifferingExposureJoinsOnMatchingPixels();
    LegacyMetadataVetoRefusalsDoNotBlockJoins();
    CameraTimesAnHourOrSecondsApartJoinOnTheirPixels();
    AppWrittenTimesNeverKeepCopiesApart();
    FarApartWholeSecondCameraTimesLeaveItToThePixels();
    ACameraFileSecondsAwayJoinsOnItsPixels();
    ACopyAndTwoFramesThatAllPassThePixelsAreOnePhoto();
    FacesWitnessOtherFrames();
    CompleteLinkKeepsThirdFilesApart();
    UserSplitStopsEveryJoin();
    ExistingItemsNeverSplitAndSweepsAreRepeatable();
    SweepScoresOnlyPairsNoVetoRefused();
    StoredRefusalsAreNotPixelTestedAgain();
  }

  private static void FindsImportMomentCandidates()
  {
    var files = new[]
    {
      File("a", time: Time("2024-05-17T14:03:22"), dhash: 0),
      File("b", time: Time("2024-05-17T14:03:22"), dhash: 0b11111),
      File("c", time: Time("2024-05-17T14:03:22"), dhash: 0b111111),
      File("d", time: Time("2024-05-17T14:03:22", "12"), dhash: 0xFF),
      File("e", time: Time("2024-05-17T14:03:22", "12"), dhash: 0),
      File("f", time: Time("2024-05-17T14:03:22", "45"), dhash: 0),
      File("g", time: Time("2024-05-17T14:03:23"), dhash: 0),
    };
    // Near dHashes are also found by the dHash index; only the pairs this rule found keep its name.
    var pairs = CopyCandidates.Find(files, NoNeighbors).Where(pair => pair.Source == CopyCandidateSource.ImportMoment).Select(pair => (pair.First, pair.Second)).ToHashSet();
    Require(pairs.Contains(("a", "b")) && !pairs.Contains(("a", "c")), "Without fractions on both, a dHash distance of 5 is a candidate and 6 is not.");
    Require(pairs.Contains(("d", "e")), "With equal fractions on both, a distance of 8 is a candidate.");
    Require(!pairs.Contains(("e", "f")), "Different fractions are never candidates by this rule.");
    Require(pairs.Contains(("a", "e")), "One file with a fraction and one without compare at 5.");
    Require(!pairs.Any(pair => pair.Item1 == "g" || pair.Item2 == "g"), "Another second is not a candidate.");
  }

  private static void FindsSmallerCopiesAndLookAlikes()
  {
    var files = new[]
    {
      File("big", time: Time("2024-05-17T14:03:22"), area: 12_000_000),
      File("small", time: Time("2024-05-18T09:00:00"), area: 2_000_000),
      File("same-day", time: Time("2024-05-17T20:00:00"), area: 12_000_000),
      File("other-day", time: Time("2024-06-01T10:00:00"), area: 12_000_000),
      File("far-twin", time: Time("2023-01-01T10:00:00"), area: 12_000_000),
      File("weak", time: Time("2024-06-02T16:00:00", weak: true), area: 12_000_000),
      File("undated", area: 12_000_000),
    };
    var neighbors = new Dictionary<string, IReadOnlyList<CopyNeighbor>>
    {
      ["small"] = new[] { new CopyNeighbor("big", 0.98f) },
      ["big"] = new[]
      {
        new CopyNeighbor("far-twin", 0.96f), new CopyNeighbor("same-day", 0.93f), new CopyNeighbor("other-day", 0.92f), new CopyNeighbor("weak", 0.91f),
        new CopyNeighbor("undated", 0.90f), new CopyNeighbor("small", 0.89f),
      },
    };
    var found = CopyCandidates.Find(files, neighbors).ToDictionary(pair => (pair.First, pair.Second), pair => pair.Source);
    Require(found.GetValueOrDefault(("big", "small")) == CopyCandidateSource.SmallerCopy, "A 0.97 look-alike with twice the pixels is a smaller copy, on any day.");
    Require(found.GetValueOrDefault(("big", "same-day")) == CopyCandidateSource.LookAlike, "A 0.90 look-alike of the same day is a candidate.");
    Require(!found.ContainsKey(("big", "other-day")), "A 0.92 look-alike of another day, both dates strong, is not a candidate.");
    Require(found.GetValueOrDefault(("big", "far-twin")) == CopyCandidateSource.LookAlike, "A 0.96 look-alike is a candidate on any day.");
    Require(found.ContainsKey(("big", "weak")) && found.ContainsKey(("big", "undated")), "A weak date or no date on either side makes a look-alike a candidate.");
  }

  private static void FindsNearDhashesThroughTheIndex()
  {
    const long Base = 0x5A5A_1234_F0F0_3C3C;
    var files = new[]
    {
      File("base", dhash: Base),
      File("four-bits", dhash: Base ^ 0b1000_0000_0001_0000_0000_0001_0001),
      File("five-bits", dhash: Base ^ 0b1_0000_0000_0010_0000_0000_0100_0000_0001_0001),
    };
    var found = CopyCandidates.Find(files, NoNeighbors).ToDictionary(pair => (pair.First, pair.Second), pair => pair.Source);
    Require(found.GetValueOrDefault(("base", "four-bits")) == CopyCandidateSource.DhashIndex, "A dHash 4 bits away is a candidate through the index, with no time and no embedding.");
    Require(!found.ContainsKey(("base", "five-bits")), "A dHash 5 bits away is not.");

    // Hundreds of flat pictures hash alike; their shared segments say nothing and are not searched.
    var flat = Enumerable.Range(0, CopyCandidates.IndexBucketLimit + 1).Select(index => File($"flat{index:000}", dhash: 0)).ToArray();
    Require(CopyCandidates.Find(flat, NoNeighbors).Count == 0, "Segments shared by more than the limit are skipped.");
    // Each of 20 equal hashes takes its 12 nearest, the lowest ids on a tie: the first 13 files pair with each other
    // (78 pairs) and the other 7 with the first 12 (84 pairs).
    var few = CopyCandidates.Find(flat.Take(20).ToArray(), NoNeighbors);
    Require(few.Count == 162 && few.All(pair => pair.Source == CopyCandidateSource.DhashIndex), $"Each file takes at most its 12 nearest dHashes, got {few.Count} pairs.");
  }

  private static void FindsTurnedCopiesThroughTurnedDhashes()
  {
    // A textured picture and a copy turned a quarter clockwise; turned back, the copy hashes as the original.
    var pixels = new byte[96 * 64 * 3];
    for (var y = 0; y < 64; y++)
    {
      for (var x = 0; x < 96; x++)
      {
        var value = (byte)((x * 7) + (y * 3) + ((x / 12 + y / 9) % 2 * 90));
        pixels[((y * 96) + x) * 3] = value;
        pixels[(((y * 96) + x) * 3) + 1] = (byte)(255 - value);
        pixels[(((y * 96) + x) * 3) + 2] = (byte)(x * 2);
      }
    }

    using var original = NetVips.Image.NewFromMemory(pixels, 96, 64, 3, NetVips.Enums.BandFormat.Uchar);
    using var turned = original.Rot90();
    var originalHash = PerceptualHash.ComputeDhash(PerceptualPixels.From(original, CancellationToken.None).DhashPixels);
    var turnedHash = PerceptualHash.ComputeDhash(PerceptualPixels.From(turned, CancellationToken.None).DhashPixels);
    var turnedBack = TurnedDhashes.From(turned);
    Require(turnedBack.Count == 3 && turnedBack.Contains(originalHash), "One of a turned copy's turned dHashes is its original's dHash.");
    Require(System.Numerics.BitOperations.PopCount((ulong)(turnedHash ^ originalHash)) > CopyCandidates.IndexDhashDistance, "The turned copy's own dHash is far from the original's.");

    var files = new[] { File("original", dhash: originalHash), File("turned", dhash: turnedHash) with { TurnedDhashes = turnedBack } };
    var found = CopyCandidates.Find(files, NoNeighbors);
    Require(found.Single() is { First: "original", Second: "turned", Source: CopyCandidateSource.DhashIndex }, "The dHash index finds the turned copy through its turned dHashes.");
  }

  private static void CandidatesSkipPairsAlreadyOneItem()
  {
    var files = new[] { File("a", time: Time("2024-05-17T14:03:22"), dhash: 1), File("b", time: Time("2024-05-17T14:03:22"), dhash: 1), File("c", time: Time("2024-05-17T14:03:22"), dhash: 1) };
    var itemOf = new Dictionary<string, string> { ["a"] = "item1", ["b"] = "item1", ["c"] = "item2" };
    var pairs = CopyCandidates.Find(files, NoNeighbors, itemOf: itemOf).Select(pair => (pair.First, pair.Second)).ToArray();
    Require(pairs.SequenceEqual(new[] { ("a", "c"), ("b", "c") }), "Files already in one minnex item are not a candidate pair.");
    var involving = CopyCandidates.Find(files, NoNeighbors, involving: new HashSet<string> { "c" }, itemOf: itemOf);
    Require(involving.Count == 2 && involving.All(pair => pair.Second == "c"), "An incremental sweep only pairs its new files.");
  }

  private static void SameBytesJoinWhateverElseIsSaid()
  {
    var files = new[]
    {
      File("a", hash: "h1", time: Time("2024-05-17T14:03:22", "12"), counters: Counters("EOS", image: "1041"), exposure: new ExposureValues(2.8, "1/120", 100)),
      File("b", hash: "h1", time: Time("2024-05-17T14:03:25", "45"), counters: Counters("EOS", image: "1042"), exposure: new ExposureValues(4, "1/60", 400)),
    };
    var result = CopyDetection.Run(files, Array.Empty<CopyCandidate>(), (_, _) => null);
    Require(result.Groups.Count == 1 && result.Groups[0].SequenceEqual(new[] { "a", "b" }), "Byte-identical files are one photo whatever their times, counters or exposure say.");
    Require(result.Decisions.Single().Signal == CopyPairSignal.SameBytes, "The decision names the same bytes.");

    // Byte-identical files are also candidates (same second, same dHash): they are neither vetoed nor scored, and
    // every pair gets one decision.
    var three = new[] { files[0], files[1], File("c", hash: "h1") };
    var candidates = new[] { CopyCandidate.Create("a", "b", CopyCandidateSource.ImportMoment), CopyCandidate.Create("b", "c", CopyCandidateSource.ImportMoment) };
    var backups = CopyDetection.Run(three, candidates, (x, y) => throw new InvalidOperationException($"Same bytes {x} and {y} must not be scored."));
    Require(backups.Groups.Single().SequenceEqual(new[] { "a", "b", "c" }), "Three byte-identical files are one photo.");
    var decided = backups.Decisions.Select(decision => (decision.First, decision.Second)).ToArray();
    Require(decided.Length == decided.Distinct().Count() && decided.Length == 3, $"Each pair has one decision, got {string.Join(", ", decided)}.");
    Require(backups.Decisions.All(decision => decision is { Outcome: CopyPairOutcome.Joined, Signal: CopyPairSignal.SameBytes, Compared: false }), "Every same-bytes pair is joined by the same bytes.");
  }

  private static void DifferentFractionsInOneSecondJoinOnTheirPixels()
  {
    var files = new[] { File("a", time: Time("2024-05-17T14:03:22", "12")), File("b", time: Time("2024-05-17T14:03:22", "45")) };
    var result = Sweep(files, 0.97, ("a", "b"));
    Require(result.Groups.Single().SequenceEqual(new[] { "a", "b" }), "Files of one second with fractions 12 and 45 are one photo when the pixels match.");
    Require(
        result.Decisions.Single() is { Outcome: CopyPairOutcome.Joined, Signal: CopyPairSignal.Pixels, Compared: true, Score: 0.97 },
        "The pixels decide; no time refuses the pair.");
  }

  private static void DifferingCountersJoinOnMatchingPixels()
  {
    var files = new[] { File("a", counters: Counters("EOS 5D", image: "1041")), File("b", counters: Counters("EOS 5D", image: "1042")) };
    var joined = Sweep(files, 0.99, ("a", "b"));
    Require(joined.Groups.Single().SequenceEqual(new[] { "a", "b" }) && joined.Decisions.Single().Signal == CopyPairSignal.Pixels, "Differing image numbers join when the pixels match.");
    Require(Sweep(files, 0.40, ("a", "b")).Decisions.Single().Signal == CopyPairSignal.VetoedByPixels, "Differing image numbers stay apart when the pixels do not match.");

    var shutter = new[] { File("a", counters: Counters("EOS 5D", shutter: "5")), File("b", counters: Counters("EOS 5D", shutter: "6")) };
    Require(Sweep(shutter, 0.99, ("a", "b")).Groups.Count == 1, "Differing shutter counts join when the pixels match.");

    var fileNumbers = new[] { File("a", counters: Counters(null, file: "100-0001")), File("b", counters: Counters(null, file: "100-0002")) };
    Require(Sweep(fileNumbers, 0.99, ("a", "b")).Groups.Count == 1, "Differing file numbers join when the pixels match.");
  }

  private static void DifferingContentIdentifiersJoinOnMatchingPixels()
  {
    var files = new[] { File("a", counters: Counters("iPhone 12", contentId: "A1")), File("b", counters: Counters("iPhone 13", contentId: "B2")) };
    var joined = Sweep(files, 0.99, ("a", "b"));
    Require(joined.Groups.Single().SequenceEqual(new[] { "a", "b" }) && joined.Decisions.Single().Signal == CopyPairSignal.Pixels, "Differing content identifiers join when the pixels match.");
    Require(Sweep(files, 0.40, ("a", "b")).Decisions.Single().Signal == CopyPairSignal.VetoedByPixels, "Differing content identifiers stay apart when the pixels do not match.");
  }

  private static void DifferingExposureJoinsOnMatchingPixels()
  {
    var differ = new[] { File("a", exposure: new ExposureValues(2.8, "1/120", 100)), File("b", exposure: new ExposureValues(4.0, "1/60", 400)) };
    var joined = Sweep(differ, 0.99, ("a", "b"));
    Require(joined.Groups.Single().SequenceEqual(new[] { "a", "b" }) && joined.Decisions.Single().Signal == CopyPairSignal.Pixels, "Differing aperture, shutter, and ISO join when the pixels match.");
    Require(Sweep(differ, 0.40, ("a", "b")).Decisions.Single().Signal == CopyPairSignal.VetoedByPixels, "Differing exposure stays apart when the pixels do not match.");
  }

  private static void LegacyMetadataVetoRefusalsDoNotBlockJoins()
  {
    foreach (var legacy in new[] { CopyPairSignal.VetoedByTime, CopyPairSignal.VetoedByCounter, CopyPairSignal.VetoedByContentId, CopyPairSignal.VetoedByExposure })
    {
      var files = new[] { File("a"), File("b") };
      var candidates = new[] { CopyCandidate.Create("a", "b", CopyCandidateSource.LookAlike) };
      var result = CopyDetection.Run(files, candidates, (_, _) => 0.96, refusedPairs: new[] { new RefusedCopyPair("a", "b", legacy) });
      Require(result.Groups.Single().SequenceEqual(new[] { "a", "b" }) && result.Decisions.Single().Signal == CopyPairSignal.Pixels, $"Legacy refusal {legacy} never blocks a join.");
    }
  }

  private static void CameraTimesAnHourOrSecondsApartJoinOnTheirPixels()
  {
    var export = new[] { File("camera", time: Time("2024-05-17T14:03:22")), File("export", time: Time("2024-05-17T13:03:22")) };
    Require(Sweep(export, 0.95, ("camera", "export")).Groups.Count == 1, "An export whose clock is a whole hour off joins its camera file when the pixels match.");
    var frame = new[] { File("camera", time: Time("2024-05-17T14:03:22")), File("frame", time: Time("2024-05-17T14:03:24")) };
    var result = Sweep(frame, 0.95, ("camera", "frame"));
    Require(result.Groups.Count == 1 && result.Decisions.Single().Signal == CopyPairSignal.Pixels, "A file two seconds later joins when the pixels match.");
  }

  private static void AppWrittenTimesNeverKeepCopiesApart()
  {
    // One picture found as a file without camera data, two Picasa re-saves, a Google Photos re-save and a Facebook save:
    // every time in them was written by an app, years apart; the pixels decide.
    var facts = new[]
    {
      Facts("plain", CaptureOrigins.None, null, "2010-01-24T18:28:49"),
      Facts("picasa", CaptureOrigins.None, null, "2013-07-05T22:15:09"),
      Facts("picasa-2", CaptureOrigins.None, null, "2013-07-05T22:16:25"),
      Facts("google", CaptureOrigins.None, null, "2013-05-11T10:11:12"),
      Facts("facebook", CaptureOrigins.Social, null, "2013-05-11T16:00:00"),
    };
    var files = facts.Select(Evidence).ToArray();
    var candidates = files.SelectMany((left, index) => files.Skip(index + 1).Select(right => CopyCandidate.Create(left.FileCopyId, right.FileCopyId, CopyCandidateSource.LookAlike))).ToArray();
    var result = CopyDetection.Run(files, candidates, (_, _) => 0.95);
    Require(result.Groups.Single().Count == 5, "All five copies join on their pixels.");
    Require(result.Decisions.All(decision => decision.Signal == CopyPairSignal.Pixels), "No time refused any pair.");
  }

  private static void FarApartWholeSecondCameraTimesLeaveItToThePixels()
  {
    // An organizer re-saved the camera file and wrote another time into it: days, half an hour, an hour and a
    // second or a year off, never with a fraction on both sides.
    foreach (var other in new[] { "2010-08-01T20:08:39", "2010-09-04T10:29:59", "2010-09-04T11:00:01", "2011-09-04T10:00:00" })
    {
      var files = new[] { Evidence(Facts("camera", CaptureOrigins.Camera, "DMC-TZ10", "2010-09-04T10:00:00")), Evidence(Facts("re-save", CaptureOrigins.Camera, "DMC-TZ10", other)) };
      Require(Sweep(files, 0.95, ("camera", "re-save")).Groups.Count == 1, $"A camera time at {other} without fractions joins on its pixels.");
      Require(Sweep(files, 0.50, ("camera", "re-save")).Decisions.Single().Signal == CopyPairSignal.VetoedByPixels, $"At {other}, pixels that differ keep the files apart.");
    }
  }

  private static void ACameraFileSecondsAwayJoinsOnItsPixels()
  {
    var files = new[] { Evidence(Facts("camera", CaptureOrigins.Camera, "GT-I9300", "2014-03-02T10:00:01")), Evidence(Facts("copy", CaptureOrigins.Camera, "GT-I9300", "2014-03-02T10:00:05")) };
    var joined = Sweep(files, 0.99, ("camera", "copy"));
    Require(joined.Groups.Count == 1 && joined.Decisions.Single().Signal == CopyPairSignal.Pixels, "A camera file four seconds away joins on its pixels.");
    Require(Sweep(files, 0.50, ("camera", "copy")).Decisions.Single().Signal == CopyPairSignal.VetoedByPixels, "Pixels that differ keep the files apart.");
  }

  private static void ACopyAndTwoFramesThatAllPassThePixelsAreOnePhoto()
  {
    var files = new[]
    {
      Evidence(Facts("frame-1", CaptureOrigins.Camera, "GoPro HERO4", "2015-07-01T10:00:01")),
      Evidence(Facts("frame-2", CaptureOrigins.Camera, "GoPro HERO4", "2015-07-01T10:00:03")),
      Evidence(Facts("app", CaptureOrigins.Social, null, "2015-07-02T08:00:00")),
    };
    var scores = new Dictionary<(string, string), double> { [("app", "frame-1")] = 0.98, [("app", "frame-2")] = 0.96, [("frame-1", "frame-2")] = 0.97 };
    var candidates = scores.Keys.Select(pair => CopyCandidate.Create(pair.Item1, pair.Item2, CopyCandidateSource.LookAlike)).ToArray();
    var result = CopyDetection.Run(files, candidates, (x, y) => scores[(x, y)]);
    Require(result.Groups.Single().SequenceEqual(new[] { "app", "frame-1", "frame-2" }), "Three files whose every pair passes the pixel test are one photo.");
    Require(
        result.Decisions.Count == 3 && result.Decisions.All(decision => decision is { Outcome: CopyPairOutcome.Joined, Signal: CopyPairSignal.Pixels }),
        "Every pair is joined by its pixels; no time refused one.");
  }

  private static void FacesWitnessOtherFrames()
  {
    var open = new ExpressionReading(5, 5, 60, 8, -10, 2, 4);
    var turned = open with { Turn = 14 };
    var first = File("a", faces: new FaceWitness(1.5, new[] { new WitnessFace(0.40, 0.30, open) }));
    var second = File("b", faces: new FaceWitness(1.51, new[] { new WitnessFace(0.43, 0.32, turned) }));
    Require(Sweep(new[] { first, second }, 0.95, ("a", "b")).Decisions.Single().Signal == CopyPairSignal.VetoedByFaces, "The same face turned 12 degrees further is another frame.");
    var reframed = second with { Faces = second.Faces! with { AspectRatio = 1.0 } };
    Require(Sweep(new[] { first, reframed }, 0.95, ("a", "b")).Groups.Count == 1, "Faces are not compared across different framings.");
    var alike = second with { Faces = new FaceWitness(1.5, new[] { new WitnessFace(0.41, 0.31, open with { Smile = 80, Turn = 9 }) }) };
    Require(Sweep(new[] { first, alike }, 0.95, ("a", "b")).Groups.Count == 1, "Readings within 30 (smile 20 apart, turn 7 × 3 = 21) are the same face.");
  }

  private static void CompleteLinkKeepsThirdFilesApart()
  {
    var files = new[] { File("a"), File("b"), File("c") };
    var scores = new Dictionary<(string, string), double> { [("a", "b")] = 0.97, [("b", "c")] = 0.90, [("a", "c")] = 0.60 };
    var candidates = scores.Keys.Select(pair => CopyCandidate.Create(pair.Item1, pair.Item2, CopyCandidateSource.LookAlike)).ToArray();
    var result = CopyDetection.Run(files, candidates, (x, y) => scores[(x, y)]);
    Require(result.Groups.Single().SequenceEqual(new[] { "a", "b" }), "C matches B but was refused with A: it stays apart.");
    Require(result.Decisions.Single(decision => decision.Second == "c" && decision.First == "b").Signal == CopyPairSignal.VetoedByGroup, "The refusal names the group.");

    var open = new ExpressionReading(5, 5, 60, 8, -10, 2, 4);
    var turned = open with { Turn = 14 };
    var faced = new[]
    {
      File("a", faces: new FaceWitness(1.5, new[] { new WitnessFace(0.40, 0.30, open) })),
      File("b"),
      File("c", faces: new FaceWitness(1.5, new[] { new WitnessFace(0.41, 0.31, turned) })),
    };
    var vetoed = CopyDetection.Run(faced, candidates, (x, y) => x == "a" && y == "c" ? throw new InvalidOperationException("A vetoed pair is never scored.") : scores[(x, y)]);
    Require(vetoed.Groups.Single().SequenceEqual(new[] { "a", "b" }), "A face veto without a pixel test keeps the group apart the same way.");
  }

  private static void UserSplitStopsEveryJoin()
  {
    var files = new[] { File("a", hash: "same"), File("b", hash: "same"), File("c") };
    var candidates = new[] { CopyCandidate.Create("a", "c", CopyCandidateSource.LookAlike), CopyCandidate.Create("b", "c", CopyCandidateSource.LookAlike) };
    var split = new[] { new RefusedCopyPair("a", "c", CopyPairSignal.UserSplit) };
    var result = CopyDetection.Run(files, candidates, (_, _) => 0.99, refusedPairs: split);
    Require(result.Groups.Single().SequenceEqual(new[] { "a", "b" }), "No sweep joins a split file back, directly or through a third file.");
    Require(result.Decisions.Single(decision => decision.First == "a" && decision.Second == "c").Signal == CopyPairSignal.UserSplit, "The split pair's decision names the user.");
    var sameBytes = CopyDetection.Run(new[] { File("a", hash: "same"), File("b", hash: "same") }, Array.Empty<CopyCandidate>(), (_, _) => null, refusedPairs: new[] { new RefusedCopyPair("a", "b", CopyPairSignal.UserSplit) });
    Require(sameBytes.Groups.Count == 0, "The user's split holds even against the same bytes.");
  }

  private static void ExistingItemsNeverSplitAndSweepsAreRepeatable()
  {
    // a and b are one minnex item from an earlier sweep; a new file c matches b well but was refused with a.
    var files = new[] { File("a"), File("b"), File("c") };
    var candidates = new[] { CopyCandidate.Create("b", "c", CopyCandidateSource.LookAlike) };
    var result = CopyDetection.Run(files, candidates, (_, _) => 0.99, existingItems: new[] { new[] { "a", "b" } }, refusedPairs: new[] { new RefusedCopyPair("a", "c", CopyPairSignal.VetoedByPixels, 0.4) });
    Require(result.Groups.Single().SequenceEqual(new[] { "a", "b" }), "An earlier refusal keeps a new file out of an existing item; the item stays whole.");

    // Equal scores join in the order of the lower id, then the higher: shuffled input gives the same groups.
    var many = Enumerable.Range(0, 12).Select(index => File(
        $"f{index:00}",
        faces: index % 3 == 0 ? new FaceWitness(1.5, new[] { new WitnessFace(0.40, 0.30, new ExpressionReading(5, 5, 60, 8, -10, index * 5, 4)) }) : null)).ToArray();
    var pairs = many.SelectMany((left, i) => many.Skip(i + 1).Select(right => CopyCandidate.Create(left.FileCopyId, right.FileCopyId, CopyCandidateSource.LookAlike))).ToArray();
    var first = CopyDetection.Run(many, pairs, (_, _) => 0.9);
    var random = new Random(3);
    var second = CopyDetection.Run(many.OrderBy(_ => random.Next()).ToArray(), pairs.OrderBy(_ => random.Next()).ToArray(), (_, _) => 0.9);
    Require(first.Groups.Select(group => string.Join(',', group)).SequenceEqual(second.Groups.Select(group => string.Join(',', group))), "A sweep over the same state gives the same groups in any input order.");
    Require(first.Groups.All(group => group.Count(id => int.Parse(id[1..]) % 3 == 0) <= 1), "Two frames with differing face expressions never share a group.");
  }

  private static void SweepScoresOnlyPairsNoVetoRefused()
  {
    var open = new ExpressionReading(5, 5, 60, 8, -10, 2, 4);
    var turned = open with { Turn = 14 };
    var files = new[]
    {
      File("a", faces: new FaceWitness(1.5, new[] { new WitnessFace(0.40, 0.30, open) })),
      File("b", faces: new FaceWitness(1.5, new[] { new WitnessFace(0.41, 0.31, turned) })),
      File("c"),
    };
    var scored = new List<(string, string)>();
    var candidates = new[] { CopyCandidate.Create("a", "b", CopyCandidateSource.ImportMoment), CopyCandidate.Create("a", "c", CopyCandidateSource.LookAlike) };
    var result = CopyDetection.Run(files, candidates, (x, y) =>
    {
      lock (scored)
      {
        scored.Add((x, y));
      }

      return null;
    });
    Require(scored.SequenceEqual(new[] { ("a", "c") }), "Only the pair no face veto refused goes to the pixel test; two frames with differing face expressions never do.");
    Require(result.Decisions.Single(decision => decision.Second == "c") is { Signal: CopyPairSignal.VetoedByPixels, Score: null, Compared: true }, "A pair without a score is refused by the pixel veto.");
  }

  private static void StoredRefusalsAreNotPixelTestedAgain()
  {
    var files = new[] { File("a"), File("b"), File("c") };
    var candidates = new[] { CopyCandidate.Create("a", "b", CopyCandidateSource.LookAlike), CopyCandidate.Create("b", "c", CopyCandidateSource.LookAlike) };
    var stored = new[] { new RefusedCopyPair("a", "b", CopyPairSignal.VetoedByPixels, 0.42), new RefusedCopyPair("b", "c", CopyPairSignal.VetoedByGroup, 0.97) };
    var scored = new List<(string, string)>();
    var result = CopyDetection.Run(
            files,
            candidates,
            (x, y) =>
            {
              lock (scored)
              {
                scored.Add((x, y));
              }

              return 0.97;
            },
            refusedPairs: stored);
    Require(scored.OrderBy(pair => pair.Item1).SequenceEqual(new[] { ("b", "c") }), "A pair the pixels refused before is not scored again; a refusal through a group is.");
    Require(result.Decisions.Single(decision => decision.Second == "b") is { Signal: CopyPairSignal.VetoedByPixels, Score: 0.42, Compared: true }, "The stored refusal decides the pair with its stored score.");
    Require(result.Groups.Select(group => string.Join(',', group)).SequenceEqual(new[] { "b,c" }), "A pair once refused through its group joins when the groups allow it now.");
  }

  private static CopyDetectionResult Sweep(IReadOnlyCollection<CopyEvidence> files, double score, (string First, string Second) pair) =>
          CopyDetection.Run(files, new[] { CopyCandidate.Create(pair.First, pair.Second, CopyCandidateSource.LookAlike) }, (_, _) => score);

  private static readonly IReadOnlyDictionary<string, IReadOnlyList<CopyNeighbor>> NoNeighbors = new Dictionary<string, IReadOnlyList<CopyNeighbor>>();

  private static CopyEvidence File(
          string id,
          string? hash = null,
          CopyMoment? time = null,
          long? dhash = null,
          CopyCounters? counters = null,
          ExposureValues? exposure = null,
          FaceWitness? faces = null,
          long area = 0) =>
          new()
          {
            FileCopyId = id,
            ContentHash = hash,
            Time = time,
            Dhash = dhash,
            Counters = counters ?? CopyCounters.None,
            Exposure = exposure ?? ExposureValues.None,
            Faces = faces,
            PixelArea = area,
          };

  private static CopyMoment Time(string second, string? subsecond = null, bool weak = false) => new(second, subsecond, weak);

  /// <summary>The stored facts of a file copy with its origin, camera model and the time its DateTimeOriginal holds.</summary>
  private static CopyFileFacts Facts(string id, string origin, string? model, string second, string? fraction = null) =>
          new(
                  id,
                  $"revision_{id}",
                  CopyFileFacts.Photo,
                  "jpeg",
                  800,
                  600,
                  origin,
                  null,
                  model ?? "No camera data",
                  "camera",
                  FileCaptureTime.None,
                  new FrameMoment(second, fraction),
                  model,
                  new FrameCounters(null, null, null),
                  null,
                  null,
                  null);

  /// <summary>What a sweep compares of a file copy with these facts.</summary>
  private static CopyEvidence Evidence(CopyFileFacts facts) =>
          CopySweep.EvidenceOf(new SweepFile(facts.FileCopyId, $"minnex_item_{facts.FileCopyId}", true, facts.RevisionId, false, null, null, null, facts), null);

  private static CopyCounters Counters(string? model, string? image = null, string? file = null, string? shutter = null, string? contentId = null) =>
          new(model, image, file, shutter, contentId);

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
