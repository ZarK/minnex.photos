using Minnex.Photos.Sidecar;

internal static class FileCopyMergeTests
{
  public static void Run()
  {
    HighestScoreShowsAndSetAsideMovesOn();
    UserChoiceWinsAndALivePhotoClipNeverShows();
    TheStillOfARawPairShowsWhateverTheRawsPreviews();
    ARawWithoutAPairRoleShowsBeforeAStill();
    MissingCanonicalShowsBestPresentCopy();
    PrecisePositionBeatsStandIn();
    SetAsideCopiesGiveNoValues();
    TheCameraDoesNotFollowTheShownFile();
    ThePositionDoesNotFollowTheShownFile();
  }

  private static void HighestScoreShowsAndSetAsideMovesOn()
  {
    var copies = new[]
    {
      Copy("small", 1600, 1200, CopyOrigin.SavedFromApp, found: 0) with { Size = 400_000, Format = "jpeg" },
      Copy("resave", 4000, 3000, CopyOrigin.None, found: 1) with { Size = 2_000_000, Format = "jpeg" },
      Copy("best", 4000, 3000, CopyOrigin.Camera, found: 2) with { Size = 5_000_000, Format = "jpeg" },
    };
    var scores = ScoresOf(copies);
    Require(CanonicalCopies.Choose(copies, scores).CanonicalFileCopyId == "best", "The highest-scoring copy shows the photo.");
    var aside = copies.Select(copy => copy.FileCopyId == "best" ? copy with { SetAside = true } : copy).ToArray();
    Require(CanonicalCopies.Choose(aside, scores).CanonicalFileCopyId == "resave", "Setting the highest-scoring copy aside shows the next best file.");
    var allAside = copies.Select(copy => copy with { SetAside = true }).ToArray();
    Require(CanonicalCopies.Choose(allAside, scores).CanonicalFileCopyId == "best", "With every file set aside, the highest-scoring copy shows again.");
    var tie = new[] { Copy("z-first", 100, 100, CopyOrigin.None, found: 1), Copy("a-later", 100, 100, CopyOrigin.None, found: 2) };
    Require(CanonicalCopies.Choose(tie, ScoresOf(tie)).CanonicalFileCopyId == "z-first", "On equal scores the earlier found copy wins.");
  }

  private static void UserChoiceWinsAndALivePhotoClipNeverShows()
  {
    var copies = new[]
    {
      Copy("camera", 4000, 3000, CopyOrigin.Camera) with { Size = 4_000_000, Format = "jpeg" },
      Copy("app", 1600, 1200, CopyOrigin.SavedFromApp) with { Size = 400_000, Format = "jpeg", SetAside = true },
      Copy("clip", 8000, 6000, CopyOrigin.Camera) with { Role = FileCopyRole.MotionClip },
    };
    var scores = ScoresOf(copies);
    var choice = CanonicalCopies.Choose(copies, scores, userChoice: "app");
    Require(choice is { CanonicalFileCopyId: "app", ChosenBy: CanonicalCopyChooser.User }, "The user's choice wins, even for a file set aside later.");
    Require(CanonicalCopies.Choose(copies, scores).CanonicalFileCopyId == "camera", "A Live Photo clip with more pixels never shows the photo.");
    Require(CanonicalCopies.Choose(copies, scores, userChoice: "clip").CanonicalFileCopyId == "camera", "A Live Photo clip is never the shown copy, even when chosen.");
    var order = CanonicalCopies.ListOrder(copies, "camera", scores).Select(copy => copy.FileCopyId).ToArray();
    Require(order[0] == "camera" && order[^1] == "clip", "The Files row lists the shown copy first and the clip last.");
  }

  /// <summary>
  /// The still of a RAW+JPEG pair shows the photo, whatever the RAW's pixels or size. Only the
  /// user's choice shows the RAW of a pair, and a RAW alone, or a RAW whose still was split off, shows its photo.
  /// </summary>
  private static void TheStillOfARawPairShowsWhateverTheRawsPreviews()
  {
    var jpeg = Copy("jpeg", 6000, 4000, CopyOrigin.Camera) with { Role = FileCopyRole.ProcessedStill, Format = "jpeg", Size = 5_000_000 };
    var raw = Copy("raw", 6000, 4000, CopyOrigin.Camera) with { Role = FileCopyRole.RawSource, IsRaw = true, Format = "arw", Size = 25_000_000 };
    var pair = new[] { jpeg, raw };
    var scores = ScoresOf(pair);
    Require(CanonicalCopies.Choose(pair, scores) is { CanonicalFileCopyId: "jpeg", ChosenBy: CanonicalCopyChooser.ShowScore }, "The still of a RAW pair shows it.");
    Require(CanonicalCopies.Choose(pair, scores, userChoice: "jpeg").CanonicalFileCopyId == "jpeg", "The user's choice of the still wins over the RAW.");
    Require(CanonicalCopies.Choose(pair, scores, userChoice: "raw") is { CanonicalFileCopyId: "raw", ChosenBy: CanonicalCopyChooser.User }, "The user's choice of the RAW shows it.");
    var smallPair = new[] { Copy("small", 600, 400, CopyOrigin.Camera) with { Role = FileCopyRole.ProcessedStill }, raw };
    Require(CanonicalCopies.Choose(smallPair, ScoresOf(smallPair)).CanonicalFileCopyId == "small", "A small still of a RAW pair still shows before the pair's RAW.");
    var rawAlone = new[] { raw with { Role = FileCopyRole.Still } };
    Require(CanonicalCopies.Choose(rawAlone, ScoresOf(rawAlone)).CanonicalFileCopyId == "raw", "A RAW alone shows its photo.");
    var rawAside = new[] { jpeg, raw with { SetAside = true } };
    Require(CanonicalCopies.Choose(rawAside, ScoresOf(rawAside)).CanonicalFileCopyId == "jpeg", "A RAW set aside does not show the photo.");
  }

  /// <summary>
  /// A RAW without the pair role, joined to a still as the same picture and not paired by its capture data, receives the
  /// RAW technical and source factors and wins over a smaller still.
  /// </summary>
  private static void ARawWithoutAPairRoleShowsBeforeAStill()
  {
    var joined = Copy("joined", 6000, 4000, CopyOrigin.Camera) with { IsRaw = true, Format = "cr2", Size = 20_000_000 };
    var smaller = Copy("smaller", 1600, 1200, CopyOrigin.Camera) with { Format = "jpeg", Size = 500_000 };
    var copies = new[] { smaller, joined };
    Require(CanonicalCopies.Choose(copies, ScoresOf(copies)).CanonicalFileCopyId == "joined", "A RAW without the pair role, joined to a still as the same picture, shows it.");
  }

  private static void MissingCanonicalShowsBestPresentCopy()
  {
    var copies = new[]
    {
      Copy("best", 4000, 3000, CopyOrigin.Camera) with { Size = 5_000_000, Format = "jpeg", Present = false },
      Copy("resave", 4000, 3000, CopyOrigin.None) with { Size = 2_000_000, Format = "jpeg" },
      Copy("small", 1600, 1200, CopyOrigin.SavedFromApp) with { Size = 400_000, Format = "jpeg" },
    };
    var choice = CanonicalCopies.Choose(copies, ScoresOf(copies));
    Require(choice is { CanonicalFileCopyId: "best", ShownFileCopyId: "resave" }, "A missing canonical copy stays canonical while the best present copy shows.");
  }

  private static void PrecisePositionBeatsStandIn()
  {
    var standIn = Copy("stand-in", 4000, 3000, CopyOrigin.Camera) with { Position = new CopyPosition(50.00000, 10.00000) };
    var precise = Copy("precise", 1600, 1200, CopyOrigin.SavedFromApp) with { Position = new CopyPosition(50.12345, 10.54321) };
    Require(new CopyPosition(50.00000, 10.00000).IsStandIn && !new CopyPosition(50.00000, 10.00001).IsStandIn, "Only both coordinates on whole hundredths are a stand-in.");
    var pair = new[] { standIn, precise };
    var merged = FileCopyMerge.Merge(pair, ScoresOf(pair));
    Require(merged.Position is { FromFileCopyId: "precise", Rule: CopyMergeRule.PrecisePosition }, "A precise position beats a stand-in.");
    var onlyStandInPair = new[] { standIn, precise with { Position = null } };
    var onlyStandIn = FileCopyMerge.Merge(onlyStandInPair, ScoresOf(onlyStandInPair));
    Require(onlyStandIn.Position is { FromFileCopyId: "stand-in", Rule: CopyMergeRule.StandInPosition }, "A stand-in is used when nothing better exists.");
  }

  private static void SetAsideCopiesGiveNoValues()
  {
    var shown = Copy("shown", 4000, 3000, CopyOrigin.None);
    var aside = Copy("aside", 4000, 3000, CopyOrigin.Camera) with
    {
      SetAside = true,
      Time = new CopyTime(At(10, 0, 0), "5", CopyTimeSource.Camera, false),
      Position = new CopyPosition(60.1234, 10.5678),
      Model = "EOS 5D",
    };
    var pair = new[] { shown, aside };
    var merged = FileCopyMerge.Merge(pair, ScoresOf(pair));
    Require(merged.Position is null && merged.Camera is null, "A file set aside never gives a value while another is not.");
  }

  /// <summary>
  /// Make and model come as one from the copy with the longest model, the lens from the copy with the longest lens; of
  /// equal lengths the copy first by quality score gives it.
  /// </summary>
  private static void TheCameraDoesNotFollowTheShownFile()
  {
    var small = Copy("small", 1600, 1200, CopyOrigin.Camera, found: 0) with { Make = "Canon", Model = "EOS 5D", Lens = "EF 24-70", Size = 500_000, Format = "jpeg" };
    var big = Copy("big", 4000, 3000, CopyOrigin.Camera, found: 1) with { Model = "Canon EOS 5D Mark IV", Lens = "EF 24-70mm f/2.8L II USM", Size = 4_000_000, Format = "jpeg" };

    static CopyMergedValue<CopyMergedCamera>? Camera(params FileCopyValues[] copies) =>
        FileCopyMerge.Merge(copies, ScoresOf(copies)).Camera;

    var camera = Camera(small, big);
    Require(
        camera is { FromFileCopyId: "big", Rule: CopyMergeRule.MostSpecificCamera } && camera.Value is { Make: null, Model: "Canon EOS 5D Mark IV", Lens: "EF 24-70mm f/2.8L II USM", LensFromFileCopyId: "big" },
        "Make and model come as one from the copy with the longest model, the lens from the one with the longest lens.");
    var swapped = Camera(small with { Lens = big.Lens }, big with { Lens = small.Lens });
    Require(
        swapped is { FromFileCopyId: "big" } && swapped.Value is { Model: "Canon EOS 5D Mark IV", Lens: "EF 24-70mm f/2.8L II USM", LensFromFileCopyId: "small" },
        "The lens comes from its own most specific copy, the model still from the other.");
    var equal = Camera(small with { Model = "Canon EOS 5D Mark II", Lens = "EF 24-70mm f/2.8L USM II" }, big);
    Require(
        equal is { FromFileCopyId: "big" } && equal.Value is { Make: null, Model: "Canon EOS 5D Mark IV", LensFromFileCopyId: "big" },
        "Of models and lenses of equal length, the copy first by quality score gives them.");

    var noModel = new[] { small with { Model = null }, big with { Model = " " } };
    Require(FileCopyMerge.Merge(noModel, ScoresOf(noModel)).Camera is null, "Without a model on any copy the photo has no camera.");
  }

  /// <summary>
  /// The position comes from the first copy that has a precise one: the copies with a camera time first, then by quality score.
  /// </summary>
  private static void ThePositionDoesNotFollowTheShownFile()
  {
    var small = Copy("small", 1600, 1200, CopyOrigin.Camera, found: 0) with { Position = new CopyPosition(59.91234, 10.75012), Size = 500_000, Format = "jpeg" };
    var big = Copy("big", 4000, 3000, CopyOrigin.Camera, found: 1) with { Position = new CopyPosition(60.39123, 5.32415), Size = 4_000_000, Format = "jpeg" };

    var pair = new[] { small, big };
    Require(
        FileCopyMerge.Merge(pair, ScoresOf(pair)).Position is { FromFileCopyId: "big", Rule: CopyMergeRule.PrecisePosition },
        "Without a camera time, the position is the one of the copy first by quality score.");
    var timed = small with { Time = new CopyTime(At(10, 0, 0), null, CopyTimeSource.Camera, false) };
    var timedPair = new[] { timed, big };
    Require(
        FileCopyMerge.Merge(timedPair, ScoresOf(timedPair)).Position is { FromFileCopyId: "small", Rule: CopyMergeRule.PrecisePosition },
        "The position of a copy with a camera time wins.");
  }

  private static IReadOnlyDictionary<string, double> ScoresOf(IReadOnlyList<FileCopyValues> copies) =>
      VisualCopyScore.Of(copies, VisualCopyWeights.Default).ToDictionary(pair => pair.Key, pair => pair.Value.Score, StringComparer.Ordinal);

  private static FileCopyValues Copy(string id, int width, int height, CopyOrigin origin, long found = 0) =>
          new() { FileCopyId = id, Width = width, Height = height, Origin = origin, FoundOrder = found };

  private static DateTime At(int hour, int minute, int second, int millisecond = 0) => new(2020, 6, 3, hour, minute, second, millisecond);

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
