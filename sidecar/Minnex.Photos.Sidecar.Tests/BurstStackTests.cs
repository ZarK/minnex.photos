using Minnex.Photos.Sidecar;

internal static class BurstStackTests
{
  public static void Run()
  {
    ItemsWithOneBurstIdFormAStackInCaptureOrder();
    DifferentBurstIdsAreDifferentStacks();
    OneItemIsNoBurst();
    ItemsWithoutATimeComeLastAndStillStack();
    CopiesWithDifferentBurstIdsJoinTheirBursts();
    ReadsFacesAsTheLandmarkerMeans();
    ClosedEyesLoseTheCover();
    SmallBackgroundFacesDoNotDecide();
    UnreadStacksChooseByPickScore();
    SunglassesYawFallbackAndPartialUnprocessed();
    UserChoiceWinsAndTiesAreStable();
  }

  private static void ItemsWithOneBurstIdFormAStackInCaptureOrder()
  {
    var frames = new[] { InBurst("c", "burst-1", 2), InBurst("a", "burst-1", 0), InBurst("b", "burst-1", 1) };
    var stacks = BurstStacks.Find(frames);
    Require(stacks.Count == 1 && stacks[0].Members.SequenceEqual(new[] { "a", "b", "c" }) && stacks[0].StackId == "a", "Items with one burst id are one stack in capture order, named by its first member.");

    var apart = new[] { InBurst("early", "burst-1", 0), InBurst("late", "burst-1", 3 * 3600), InBurst("middle", "burst-1", 40) };
    Require(BurstStacks.Find(apart).Single().Members.SequenceEqual(new[] { "early", "middle", "late" }), "A gap of hours between frames does not break a burst: only the burst id decides.");

    var twoCopies = new[] { InBurst("a", "burst-1", 0), InBurst("a", "burst-1", 0), InBurst("b", "burst-1", 1) };
    Require(BurstStacks.Find(twoCopies).Single().Members.SequenceEqual(new[] { "a", "b" }), "Two copies of one item with the same burst id are one member.");
  }

  private static void DifferentBurstIdsAreDifferentStacks()
  {
    var frames = new[] { InBurst("a", "burst-1", 0), InBurst("x", "burst-2", 0.5), InBurst("b", "burst-1", 1), InBurst("y", "burst-2", 1.5) };
    var stacks = BurstStacks.Find(frames);
    Require(stacks.Count == 2 && stacks[0].Members.SequenceEqual(new[] { "a", "b" }) && stacks[1].Members.SequenceEqual(new[] { "x", "y" }), "Frames taken in the same seconds with two burst ids are two stacks.");
  }

  private static void OneItemIsNoBurst()
  {
    Require(BurstStacks.Find(Array.Empty<BurstFrame>()).Count == 0, "No frames, no stacks.");
    Require(BurstStacks.Find(new[] { InBurst("a", "burst-1", 0) }).Count == 0, "One item with a burst id is not a stack.");
    Require(BurstStacks.Find(new[] { InBurst("a", "burst-1", 0), InBurst("a", "burst-2", 0) }).Count == 0, "One item with two burst ids is still one item, not a stack.");
    Require(BurstStacks.Find(new[] { InBurst("a", "burst-1", 0), InBurst("b", "burst-2", 1) }).Count == 0, "Two items with different burst ids are two bursts of one item each.");
  }

  private static void ItemsWithoutATimeComeLastAndStillStack()
  {
    var frames = new[] { InBurst("z", "burst-1", null), InBurst("b", "burst-1", 1), InBurst("y", "burst-1", null), InBurst("a", "burst-1", 0) };
    Require(BurstStacks.Find(frames).Single().Members.SequenceEqual(new[] { "a", "b", "y", "z" }), "Items without a time follow those with one, then by id.");
    Require(BurstStacks.Find(new[] { InBurst("b", "burst-1", null), InBurst("a", "burst-1", null) }).Single().Members.SequenceEqual(new[] { "a", "b" }), "A burst of items without times is still a stack, by id.");
  }

  private static void CopiesWithDifferentBurstIdsJoinTheirBursts()
  {
    var frames = new[]
    {
      InBurst("a", "burst-1", 0), InBurst("b", "burst-1", 1),
      InBurst("b", "burst-2", 1), InBurst("c", "burst-2", 2),
      InBurst("c", "burst-3", 2), InBurst("d", "burst-3", 3),
      InBurst("p", "burst-4", 0), InBurst("q", "burst-4", 1),
    };
    var stacks = BurstStacks.Find(frames);
    Require(stacks.Count == 2 && stacks[0].Members.SequenceEqual(new[] { "a", "b", "c", "d" }) && stacks[1].Members.SequenceEqual(new[] { "p", "q" }), "Items whose copies carry two burst ids join those bursts, through a chain of them, and no other.");
  }

  private static void ReadsFacesAsTheLandmarkerMeans()
  {
    var open = ExpressionLook.From(new ExpressionReading(10, 12, 50, 8, -10, 3, 4));
    Require(open is { Closed: false, Smiling: true, AtCamera: true } && open.Eyes == 1 && open.Look == 1, "A frontal open-eyed smile reads open, smiling and at the camera.");
    var shut = ExpressionLook.From(new ExpressionReading(70, 55, 10, 8, -10, 3, 4));
    Require(shut is { Closed: true, Smiling: false } && Math.Abs(shut.Eyes - (0.375 * 0.9)) < 1e-9, "Blinks of 70 and 55 are closed eyes; eyes = (1 - (55 - 30) / 40) × (1 - 0.2 × (70 - 50) / 40).");
    var away = ExpressionLook.From(new ExpressionReading(0, 0, 0, 60, -10, 40, 4));
    Require(!away.AtCamera && away.Look == 0, "A head turned 40 degrees looks away.");
  }

  private static void ClosedEyesLoseTheCover()
  {
    var open = new ExpressionReading(5, 5, 20, 8, -10, 2, 4);
    var closed = new ExpressionReading(80, 85, 20, 8, -10, 2, 4);
    var frames = new[]
    {
      Frame("blink", 0, 50, Face(200, 0.5, closed)),
      Frame("open", 1, 50, Face(200, 0.5, open)),
    };
    var cover = StackCovers.Choose(frames);
    Require(cover is { CoverMinnexItemId: "open", ChosenBy: CoverChooser.Faces }, "With equal pick scores, the frame without closed eyes shows the stack, chosen by faces.");
    Require(cover.Tallies[0] is { MainFaces: 1, Closed: 1, HasClosedEyes: true } && cover.Tallies[1].Closed == 0, "The tally marks the frame with closed eyes.");
  }

  private static void SmallBackgroundFacesDoNotDecide()
  {
    var open = new ExpressionReading(5, 5, 20, 8, -10, 2, 4);
    var closed = new ExpressionReading(80, 85, 20, 8, -10, 2, 4);
    var frames = new[]
    {
      // A stranger far behind, a quarter the size of the main face, blinks in the better-scored frame.
      Frame("sharper", 0, 52, Face(200, 0.3, open), Face(48, 0.8, closed)),
      Frame("softer", 1, 50, Face(200, 0.3, open), Face(48, 0.8, open)),
    };
    Require(StackCovers.MainFaces(frames[0]).Count == 1, "A face under 40% of the largest is not a main face.");
    Require(StackCovers.Choose(frames).CoverMinnexItemId == "sharper", "A small background face does not change the cover.");
    var tiny = new StackFace(30, 1024, 0.5, ExpressionReadingState.Read, open, 10);
    Require(StackCovers.MainFaces(Frame("x", 0, 0, tiny)).Count == 0 && StackCovers.MainFaces(Frame("y", 0, 0, tiny with { Size = 32 })).Count == 1, "On the 1,024 px tier the readable size is 32 px (40 px at 1,280).");
  }

  private static void UnreadStacksChooseByPickScore()
  {
    var open = new ExpressionReading(5, 5, 20, 8, -10, 2, 4);
    var closed = new ExpressionReading(80, 85, 20, 8, -10, 2, 4);
    var frames = new[]
    {
      Frame("best-look", 0, 70, Face(200, 0.5, closed)),
      Frame("waiting", 1, 50, new StackFace(200, 1280, 0.5, ExpressionReadingState.NotProcessed, null, 20)),
    };
    var cover = StackCovers.Choose(frames);
    Require(cover is { CoverMinnexItemId: "best-look", ChosenBy: CoverChooser.Look }, "Until every main face is processed, the pick score alone chooses.");
    Require(cover.Tallies[1] is { MainFaces: 1, Read: 0 }, "An unprocessed face is a main face without a reading, and says nothing about eyes.");

    var turnedAway = new[] { Frame("a", 0, 50, new StackFace(200, 1280, 0.5, ExpressionReadingState.NotFitted, null, 20)), Frame("b", 1, 51, new StackFace(200, 1280, 0.5, ExpressionReadingState.NotFitted, null, 20)) };
    Require(StackCovers.Choose(turnedAway) is { CoverMinnexItemId: "b", ChosenBy: CoverChooser.Look }, "Faces that were processed but never fitted give no face score.");
    var mixed = new[] { Frame("a", 0, 50, Face(200, 0.5, closed)), Frame("b", 1, 50, new StackFace(200, 1280, 0.5, ExpressionReadingState.NotFitted, null, 20)) };
    Require(StackCovers.Choose(mixed).CoverMinnexItemId == "b", "A face that could not be read (0.3) counts above closed eyes.");
  }

  private static void SunglassesYawFallbackAndPartialUnprocessed()
  {
    var open = new ExpressionReading(5, 5, 25, 8, -10, 2, 4);
    var withShades = new StackFace(200, 1280, 0.5, ExpressionReadingState.Read, open, 20, Eyewear: "sunglasses");
    var bareEyes = new StackFace(200, 1280, 0.5, ExpressionReadingState.Read, open, 20, Eyewear: "none");
    var shadesFrames = new[] { Frame("shades", 0, 50, withShades), Frame("clear", 1, 50, bareEyes) };
    Require(StackCovers.Choose(shadesFrames) is { CoverMinnexItemId: "clear", ChosenBy: CoverChooser.Faces }, "Clear eyes outscore sunglasses at equal pick score.");

    // When a second main face is NotFitted, yaw fallback prefers the more frontal face over a profile turn.
    var turned = new StackFace(200, 1280, 0.7, ExpressionReadingState.NotFitted, null, 20, Yaw: 1.1);
    var frontal = new StackFace(200, 1280, 0.7, ExpressionReadingState.NotFitted, null, 20, Yaw: 0.08);
    var yawFrames = new[]
    {
      Frame("turned", 0, 50, Face(200, 0.3, open), turned),
      Frame("frontal", 1, 50, Face(200, 0.3, open), frontal),
    };
    Require(StackCovers.Choose(yawFrames) is { CoverMinnexItemId: "frontal", ChosenBy: CoverChooser.Faces },
        "NotFitted yaw fallback prefers a frontal face over a profile turn.");

    // Partial NotProcessed: a single unprocessed face inside an otherwise processed frame does not discard face scoring for the whole stack!
    var closed = new ExpressionReading(85, 90, 5, 8, -10, 2, 4);
    var partialFrames = new[]
    {
      Frame("blink", 0, 52, Face(200, 0.3, closed), Face(200, 0.7, open)),
      Frame("open", 1, 50, Face(200, 0.3, open), new StackFace(200, 1280, 0.7, ExpressionReadingState.NotProcessed, null, 20)),
    };
    Require(StackCovers.Choose(partialFrames) is { CoverMinnexItemId: "open", ChosenBy: CoverChooser.Faces },
        "A single NotProcessed face inside an otherwise processed frame does not discard face scoring.");
  }

  private static void UserChoiceWinsAndTiesAreStable()
  {
    var frames = new[] { Frame("c", 2, 50), Frame("a", 0, 50), Frame("b", 1, 50) };
    Require(StackCovers.Choose(frames) is { CoverMinnexItemId: "a", ChosenBy: CoverChooser.Look }, "Equal scores go to the earliest frame.");
    Require(StackCovers.Choose(frames.Reverse().ToArray()).CoverMinnexItemId == "a", "The same cover under another sort.");
    var chosen = frames.Select(frame => frame.MinnexItemId == "c" ? frame with { ChosenByUser = true } : frame).ToArray();
    Require(StackCovers.Choose(chosen) is { CoverMinnexItemId: "c", ChosenBy: CoverChooser.User }, "The user's choice wins.");
  }

  private static BurstFrame InBurst(string id, string burstId, double? seconds) =>
          new(burstId, id, seconds is null ? null : new DateTime(2024, 5, 17, 14, 3, 0).AddSeconds(seconds.Value));

  private static StackFrame Frame(string id, int second, double pick, params StackFace[] faces) =>
          new(id, new DateTime(2024, 5, 17, 14, 3, second), pick, ChosenByUser: false, faces);

  private static StackFace Face(double size, double centreX, ExpressionReading expression) =>
          new(size, 1280, centreX, ExpressionReadingState.Read, expression, 20);

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
