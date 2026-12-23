using Minnex.Photos.Sidecar;

/// <summary>
/// The stack levels above bursts as pure rules: photos taken seconds apart and alike are one moment, minutes apart
/// and alike one look-alike stack, a run that stays close to how it began one scene; each level holds whole stacks of
/// the level below, a slow drift does not chain, two scenes shot side by side stay apart, and a photo without a time
/// or an embedding stays with its burst alone.
/// </summary>
internal static class StackLevelTests
{
  private const int Dimensions = 64;

  public static void Run()
  {
    SecondsApartAndAlikeAreOneMoment();
    MinutesApartAreLookAlikesNotAMoment();
    ASlowDriftStartsANewStackAtEachLevel();
    BurstsStayWholeAtEveryLevel();
    TwoScenesShotSideBySideStayApart();
    AMomentLastsAMinuteAtMost();
    PhotosWithoutAnEmbeddingOrATimeKeepToTheirBurst();
    TheStackIsNamedByItsFirstPhoto();
    NamesAndTextFormsReadBack();
    Console.WriteLine("Stack level tests passed.");
  }

  private static void SecondsApartAndAlikeAreOneMoment()
  {
    var groups = StackLevels.Group(new[]
    {
      Frame("a", 1, 0, Look(0, 0)),
      Frame("b", 2, 2, Look(0, 10)),
      Frame("c", 3, 4, Look(0, 15)),
      Frame("d", 4, 6, Look(1, 0)),
    });
    Require(groups["a"].Moment == 1 && groups["b"].Moment == 1 && groups["c"].Moment == 1, "Photos seconds apart that look alike are one moment.");
    Require(!groups.ContainsKey("d"), "A photo of something else taken in the same seconds is in no stack at any level.");
    Require(groups["a"].LookAlike == 1 && groups["a"].Scene == 1, "A moment is a look-alike stack and a scene too.");
  }

  private static void MinutesApartAreLookAlikesNotAMoment()
  {
    var groups = StackLevels.Group(new[]
    {
      Frame("a", 1, 0, Look(0, 0)),
      Frame("b", 2, 90, Look(0, 5)),
      Frame("c", 3, 90 + 400, Look(0, 5)),
      Frame("d", 4, 90 + 400 + 600, Look(0, 5)),
    });
    Require(groups["a"].Moment == 0 && groups["b"].Moment == 0, "Photos a minute and a half apart are no moment, however alike.");
    Require(groups["a"].LookAlike == 1 && groups["b"].LookAlike == 1, "Alike photos minutes apart are one look-alike stack.");
    Require(groups["c"].LookAlike == 0, "A pause of more than five minutes ends a look-alike stack.");
    Require(groups["a"].Scene == 1 && groups["c"].Scene == 1 && groups["d"].Scene == 1, "Pauses of up to a quarter of an hour stay within one scene.");
  }

  private static void ASlowDriftStartsANewStackAtEachLevel()
  {
    // A time-lapse every five seconds, each frame eight degrees on: neighbours always look alike, the run does not.
    var frames = Enumerable.Range(0, 12).Select(i => Frame($"f{i}", i + 1, i * 5, Look(0, i * 8))).ToArray();
    var groups = StackLevels.Group(frames);
    Require(groups["f0"].Moment == 1 && groups["f3"].Moment == 1, "Frames up to 24 degrees from the first stay in its moment.");
    Require(groups["f4"].Moment == 5 && groups["f8"].Moment == 9, "The frame 32 degrees from the first starts a moment of its own, though it looks like the frame before.");
    Require(groups["f4"].LookAlike == 5, "A look-alike stack does not take a moment that drifted 32 degrees from its first frame either.");
    Require(groups["f7"].Scene == 1 && groups["f8"].Scene == 9 && groups["f11"].Scene == 9, "A scene takes whole moments that begin within 38 degrees of how it began; the next starts a new scene.");
  }

  private static void BurstsStayWholeAtEveryLevel()
  {
    var groups = StackLevels.Group(new[]
    {
      Frame("w", 1, 0, Look(0, 0)),
      Frame("x", 2, 2, Look(0, 5), burst: 7),
      Frame("y", 3, 3, Look(1, 0), burst: 7),
    });
    Require(groups["w"].Moment == 1 && groups["x"].Moment == 1 && groups["y"].Moment == 1, "A burst joins as a whole: its first frame looks like the moment, and its other frame comes along.");
    Require(groups["y"].Scene == groups["x"].Scene, "A burst stays whole at every level.");

    var alone = StackLevels.Group(new[] { Frame("x", 1, 0, Look(0, 0), burst: 7), Frame("y", 2, 1, Look(1, 0), burst: 7) });
    Require(alone["x"].Moment == 1 && alone["y"].Moment == 1 && alone["x"].Scene == 1, "A burst alone is its own stack at every level.");
  }

  private static void TwoScenesShotSideBySideStayApart()
  {
    var frames = Enumerable.Range(0, 8).Select(i => Frame($"p{i}", i + 1, i * 2, Look(i % 2, i))).ToArray();
    var groups = StackLevels.Group(frames);
    Require(groups["p0"].Moment == 1 && groups["p2"].Moment == 1 && groups["p4"].Moment == 1 && groups["p6"].Moment == 1, "The frames of one scene are one moment though the other scene's frames fall between them.");
    Require(groups["p1"].Moment == 2 && groups["p7"].Moment == 2, "The other scene is a moment of its own.");
    Require(groups["p1"].Scene == 2, "Two scenes shot side by side stay apart at every level.");
  }

  private static void AMomentLastsAMinuteAtMost()
  {
    var frames = Enumerable.Range(0, 16).Select(i => Frame($"t{i}", i + 1, i * 8, Look(0, 0))).ToArray();
    var groups = StackLevels.Group(frames);
    Require(groups["t0"].Moment == 1 && groups["t7"].Moment == 1 && groups["t8"].Moment == 9, "A moment ends a minute after its first frame, however alike the frames go on.");
    Require(frames.All(frame => groups[frame.MinnexItemId].LookAlike == 1), "The look-alike stack holds the whole two minutes.");
  }

  private static void PhotosWithoutAnEmbeddingOrATimeKeepToTheirBurst()
  {
    var groups = StackLevels.Group(new[]
    {
      Frame("a", 1, 0, Look(0, 0)),
      Frame("b", 2, 1, null),
      Frame("c", 3, 2, Look(0, 1), burst: 9),
      Frame("d", 4, null, Look(0, 1), burst: 9),
      Frame("e", 5, null, Look(0, 1)),
    });
    Require(!groups.ContainsKey("b"), "A photo without an embedding joins nothing by its look.");
    Require(groups["d"].Moment == groups["c"].Moment && groups["c"].Moment == 1, "A burst frame without a time stays with its burst, which joins the moment.");
    Require(!groups.ContainsKey("e"), "A photo without a time joins nothing outside its burst.");
  }

  private static void TheStackIsNamedByItsFirstPhoto()
  {
    var groups = StackLevels.Group(new[] { Frame("late", 3, 4, Look(0, 0)), Frame("early", 9, 0, Look(0, 2)), Frame("middle", 1, 2, Look(0, 1)) });
    Require(groups.Values.All(group => group.Moment == 9), "A stack is named by the ordinal of its first photo in time, whatever order the frames come in.");
  }

  private static void NamesAndTextFormsReadBack()
  {
    foreach (var level in Enum.GetValues<StackLevel>())
    {
      Require(StackLevels.Parse(StackLevels.Name(level)) == level, $"The name of {level} reads back.");
      if (level != StackLevel.Photos)
      {
        Require(StackLevels.ParseText(StackLevels.Text(level, 42)) == (level, 42), $"The text form of a {level} stack reads back.");
      }
    }

    Require(StackLevels.Parse("everything") is null && StackLevels.ParseText("pile_4") is null, "Unknown names read as nothing.");
  }

  private static StackLevelFrame Frame(string id, long ordinal, double? seconds, sbyte[]? look, long burst = 0) =>
      new(id, ordinal, seconds is null ? null : (long)(seconds.Value * 1000), burst, look, look is null ? null : "test-model");

  /// <summary>An embedding in the plane of one scene, turned by some degrees: two looks of a scene have the cosine of the angle between them; looks of two scenes have none in common.</summary>
  private static sbyte[] Look(int scene, double degrees)
  {
    var vector = new sbyte[Dimensions];
    var radians = degrees * Math.PI / 180;
    vector[scene * 2] = (sbyte)Math.Round(Math.Cos(radians) * 127);
    vector[(scene * 2) + 1] = (sbyte)Math.Round(Math.Sin(radians) * 127);
    return vector;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
