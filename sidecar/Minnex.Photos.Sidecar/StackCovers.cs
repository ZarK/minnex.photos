namespace Minnex.Photos.Sidecar;

/// <summary>Whether the face reading stage has read a face.</summary>
public enum ExpressionReadingState
{
  NotProcessed,

  /// <summary>Processed, and the landmarker could not fit it: turned away or hidden.</summary>
  NotFitted,
  Read,
}

/// <summary>
/// A detected face of a stack member: its size (the shorter side of its box, in pixels of the picture the detector
/// read) and that picture's long side, its box centre across the picture (0 to 1), its reading and its sharpness
/// (variance of the Laplacian of the aligned crop). <paramref name="Readable"/> says whether the reading stage reads
/// it (40 px at 1,280 px, scaled to the picture by the detection's own pixel scale); without it the size decides.
/// </summary>
public sealed record StackFace(
        double Size,
        int DetectionLongSide,
        double CentreX,
        ExpressionReadingState State,
        ExpressionReading? Expression,
        double? Sharpness,
        bool? Readable = null,
        string? FaceId = null,
        string? Eyewear = null,
        double? Yaw = null);

/// <summary>
/// A member of a stack with what its cover choice reads. <paramref name="FacesKnown"/> is false while face detection
/// has not run for the revision it shows: its faces are unknown, so the stack has no face score yet.
/// <paramref name="ApplePick"/> says whether Apple Photos picked the frame of its burst: 2 when the person did, 1 when
/// Apple Photos did, else 0. Only the covers of bursts read it.
/// </summary>
public sealed record StackFrame(
        string MinnexItemId,
        DateTime? CapturedAt,
        double PickScore,
        bool ChosenByUser,
        IReadOnlyList<StackFace> Faces,
        bool FacesKnown = true,
        int ApplePick = 0);

public enum CoverChooser
{
  User,

  /// <summary>The frame of a burst the person picked in Apple Photos, else the one Apple Photos picked.</summary>
  Apple,
  Faces,
  Look,
}

/// <summary>
/// What a face shows, each part 0 to 1: eyes open, smile and look to the camera, and the plain answers the photo
/// view words: closed eyes, smiling, at the camera.
/// </summary>
public readonly record struct ExpressionLook(double Eyes, double Smile, double Look, bool Closed, bool Smiling, bool AtCamera)
{
  /// <summary>
  /// A face straight to the camera rests a little off zero (the head tilted 4 degrees, the eyes a little to the side);
  /// the eyes may look a good way up or down, as a camera is often held above or below them.
  /// </summary>
  public static ExpressionLook From(ExpressionReading reading)
  {
    var shut = Math.Min(reading.BlinkLeft, reading.BlinkRight);
    var eyes = (1 - Clamp((shut - 30) / 40.0)) * (1 - (0.2 * Clamp((Math.Max(reading.BlinkLeft, reading.BlinkRight) - 50) / 40.0)));
    var head = (1 - Clamp((Math.Abs(reading.Turn) - 8) / 25.0)) * (1 - Clamp((Math.Abs(reading.Tilt - 4) - 10) / 25.0));
    var gaze = 1 - Clamp(Math.Max(Math.Max((Math.Abs(reading.Sideways - 8) - 22) / 35.0, (-40 - reading.Up) / 30.0), (reading.Up - 25) / 30.0));
    var look = head * gaze;
    return new ExpressionLook(eyes, Clamp(reading.Smile / 70.0), look, shut >= 50, reading.Smile >= 45, look >= 0.6);
  }

  private static double Clamp(double value) => Math.Min(1, Math.Max(0, value));
}

/// <summary>The main faces of one frame, in words the film strip and the Stack row use.</summary>
public sealed record FrameFaceTally(string MinnexItemId, int MainFaces, int Read, int Closed, int Smiling, int AtCamera)
{
  public bool HasClosedEyes => Closed > 0;
}

/// <summary>The cover of a stack, who chose it, and the face tally of every frame.</summary>
public sealed record StackCover(string CoverMinnexItemId, CoverChooser ChosenBy, IReadOnlyList<FrameFaceTally> Tallies);

/// <summary>
/// The minnex item that shows a stack: the user's choice, else the frame of a burst the person picked in Apple Photos, else the
/// one Apple Photos picked, else the frame with the highest pick score plus 60 times
/// its face score, where eyes open, smiles, faces to the camera and sharp faces lift a frame and one person blinking
/// spoils a group. Without face scores the pick score alone decides. Equal scores go to the earliest capture time,
/// then the lower minnex item id, so a tile shows the same cover in every layout and sort. The frames are the members
/// the tile holds, so a filter that leaves out members can change the cover.
/// </summary>
public static class StackCovers
{
  public const double FaceWeight = 60;
  public const double UnreadFace = 0.3;
  public const int MaximumFaces = 6;
  public const double MainFaceShare = 0.4;

  /// <summary>Face size and detection input at which the 40 px threshold was set: the 1,280 px preview.</summary>
  public const double ReadableFaceSize = 40;
  public const int ReferenceLongSide = 1280;

  public static StackCover Choose(IReadOnlyList<StackFrame> frames)
  {
    ArgumentNullException.ThrowIfNull(frames);
    if (frames.Count == 0)
    {
      throw new ArgumentException("A stack has at least one frame.", nameof(frames));
    }

    var mains = frames.Select(MainFaces).ToArray();
    var tallies = frames.Select((frame, index) => Tally(frame.MinnexItemId, mains[index])).ToArray();
    var chosen = frames.FirstOrDefault(frame => frame.ChosenByUser);
    if (chosen is not null)
    {
      return new StackCover(chosen.MinnexItemId, CoverChooser.User, tallies);
    }

    var faceScores = frames.All(frame => frame.FacesKnown) ? FaceScores(mains) : null;
    var applePick = frames.Max(frame => frame.ApplePick);
    var best = -1;
    var bestScore = double.NegativeInfinity;
    for (var index = 0; index < frames.Count; index++)
    {
      if (frames[index].ApplePick != applePick)
      {
        continue;
      }

      var score = frames[index].PickScore + (faceScores is null ? 0 : FaceWeight * faceScores[index]);
      if (best < 0 || score > bestScore || (score == bestScore && Earlier(frames[index], frames[best])))
      {
        best = index;
        bestScore = score;
      }
    }

    var chooser = applePick > 0 ? CoverChooser.Apple : faceScores is null ? CoverChooser.Look : CoverChooser.Faces;
    return new StackCover(frames[best].MinnexItemId, chooser, tallies);
  }

  /// <summary>
  /// The faces that make a photo: those big enough to read (40 px on a 1,280 px input, scaled to the detector's input)
  /// that are at least 40% the size of the largest such face, left to right. A stranger far behind does not decide.
  /// </summary>
  public static IReadOnlyList<StackFace> MainFaces(StackFrame frame)
  {
    ArgumentNullException.ThrowIfNull(frame);
    var readable = frame.Faces.Where(face => face.Readable ?? face.Size >= ReadableFaceSize * face.DetectionLongSide / ReferenceLongSide).ToArray();
    if (readable.Length == 0)
    {
      return readable;
    }

    var largest = readable.Max(face => face.Size);
    return readable.Where(face => face.Size >= largest * MainFaceShare).OrderBy(face => face.CentreX).ToArray();
  }

  /// <summary>
  /// A face score per frame, or null while a frame's faces are not known yet (<see cref="FaceScores(IReadOnlyList{IReadOnlyList{StackFace}})"/>).
  /// </summary>
  public static double[]? FaceScores(IReadOnlyList<StackFrame> frames)
  {
    ArgumentNullException.ThrowIfNull(frames);
    return frames.All(frame => frame.FacesKnown) ? FaceScores(frames.Select(MainFaces).ToArray()) : null;
  }

  /// <summary>
  /// A face score per frame, 0 to 1, or null when the stack has no main face, no main face with a reading, or a frame
  /// with main faces whose faces have not been processed at all yet. A single unprocessed face inside an otherwise
  /// processed frame scores as <see cref="UnreadFace"/> rather than dropping face scoring for the whole stack.
  /// n is the most main faces of any frame (at most 6); each frame takes its n best faces, filling missing ones with
  /// 0.3, and scores 0.6 × the mean + 0.4 × the worst.
  /// </summary>
  public static double[]? FaceScores(IReadOnlyList<IReadOnlyList<StackFace>> mains)
  {
    ArgumentNullException.ThrowIfNull(mains);
    var n = Math.Min(MaximumFaces, mains.Count == 0 ? 0 : mains.Max(faces => faces.Count));
    var all = mains.SelectMany(faces => faces).ToArray();
    if (n == 0
        || !all.Any(face => face.State == ExpressionReadingState.Read)
        || mains.Any(faces => faces.Count > 0 && faces.All(face => face.State == ExpressionReadingState.NotProcessed)))
    {
      return null;
    }

    var sharpest = Math.Max(1, all.Max(face => face.Sharpness ?? 0));
    return mains.Select(faces =>
    {
      var qualities = faces.Select(face => Quality(face, sharpest)).OrderByDescending(quality => quality).Take(n).ToList();
      while (qualities.Count < n)
      {
        qualities.Add(UnreadFace);
      }

      return (0.6 * qualities.Average()) + (0.4 * qualities.Min());
    }).ToArray();
  }

  private static double Quality(StackFace face, double sharpest)
  {
    if (face.State == ExpressionReadingState.NotFitted)
    {
      if (face.Yaw is { } yaw && double.IsFinite(yaw))
      {
        var turn = Math.Abs(yaw);
        var frontal = turn <= 0.35 ? 1.0 : Math.Clamp(1.0 - ((turn - 0.35) / 0.85), 0.33, 1.0);
        return UnreadFace * frontal;
      }

      return UnreadFace;
    }

    if (face.State != ExpressionReadingState.Read || face.Expression is not { } expression)
    {
      return UnreadFace;
    }

    var look = ExpressionLook.From(expression);
    var score = look.Eyes * (0.4 + (0.25 * look.Smile) + (0.15 * look.Look) + (0.2 * Math.Min(1, (face.Sharpness ?? 0) / sharpest)));
    if (string.Equals(face.Eyewear, "sunglasses", StringComparison.OrdinalIgnoreCase))
    {
      score *= 0.78;
    }

    return score;
  }

  private static FrameFaceTally Tally(string minnexItemId, IReadOnlyList<StackFace> mains)
  {
    var looks = mains.Where(face => face.State == ExpressionReadingState.Read && face.Expression is not null).Select(face => ExpressionLook.From(face.Expression!.Value)).ToArray();
    return new FrameFaceTally(minnexItemId, mains.Count, looks.Length, looks.Count(look => look.Closed), looks.Count(look => look.Smiling), looks.Count(look => look.AtCamera));
  }

  private static bool Earlier(StackFrame candidate, StackFrame current)
  {
    var byTime = Nullable.Compare(candidate.CapturedAt, current.CapturedAt);
    if (candidate.CapturedAt is null != current.CapturedAt is null)
    {
      // A frame with a time comes before one without.
      return candidate.CapturedAt is not null;
    }

    return byTime < 0 || (byTime == 0 && string.CompareOrdinal(candidate.MinnexItemId, current.MinnexItemId) < 0);
  }
}
