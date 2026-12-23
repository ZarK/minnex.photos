namespace Minnex.Photos.Sidecar;

/// <summary>Where a file came from, by its own metadata (the capture profile's origin kind).</summary>
public enum CopyOrigin
{
  /// <summary>No camera data, or unknown.</summary>
  None,
  Camera,

  /// <summary>Saved from a messaging or social app.</summary>
  SavedFromApp,
  Screenshot,
  Scan,
}

/// <summary>The part a file copy plays in its capture.</summary>
public enum FileCopyRole
{
  Still,
  ProcessedStill,

  /// <summary>The clip of a Live Photo; never shown for the photo, never counted in ×N.</summary>
  MotionClip,

  /// <summary>The RAW of a RAW+JPEG pair: its still shows the photo unless the user chose the RAW; never counted in ×N.</summary>
  RawSource,
}

/// <summary>Where a file copy's own capture time came from.</summary>
public enum CopyTimeSource
{
  Camera,
  Sidecar,
  FileName,
  Folder,
  FileDate,
}

/// <summary>
/// A file copy's own capture time: the local wall-clock time, the real fraction digits when the file wrote a non-zero
/// fraction, where it came from, and whether it is a stand-in (a time an export wrote for a whole batch, a date only).
/// The per-copy values come from metadata resolution; the stand-in rule is the capture profile's.
/// </summary>
public sealed record CopyTime(DateTime Local, string? FractionDigits, CopyTimeSource Source, bool IsStandIn);

/// <summary>A GPS position in degrees.</summary>
public readonly record struct CopyPosition(double Latitude, double Longitude)
{
  /// <summary>
  /// Both coordinates on whole hundredths of a degree (50.00000, 10.00000): a stand-in an app wrote, not a fix.
  /// </summary>
  public bool IsStandIn => OnHundredth(Latitude) && OnHundredth(Longitude);

  private static bool OnHundredth(double value) => Math.Abs((value * 100) - Math.Round(value * 100)) < 1e-6;
}

/// <summary>One file copy of a minnex item, with the values the visual copy score and merged values read.</summary>
public sealed record FileCopyValues
{
  public required string FileCopyId { get; init; }

  /// <summary>The order the file copy was found in; of files with equal scores the earlier found shows.</summary>
  public long FoundOrder { get; init; }

  /// <summary>The file's size in bytes; 0 when not known.</summary>
  public long Size { get; init; }

  /// <summary>The file's format, such as jpeg or heic; null when not known.</summary>
  public string? Format { get; init; }

  /// <summary>The host-independent evidence path (parent folders, source folder root, and relative path).</summary>
  public string EvidencePath { get; init; } = string.Empty;

  /// <summary>Technical media evidence read from the copy's mapped profile and large preview decode path.</summary>
  public VisualCopyEvidence? Evidence { get; init; }

  /// <summary>Decoded pixel size after orientation (the layout size when that is unknown).</summary>
  public int Width { get; init; }

  public int Height { get; init; }

  public CopyOrigin Origin { get; init; }

  public FileCopyRole Role { get; init; } = FileCopyRole.Still;

  /// <summary>The file is a RAW: it holds more of the picture than any still made from it.</summary>
  public bool IsRaw { get; init; }

  /// <summary>The user set the file aside: it stays, but never shows the photo or gives values while another does not.</summary>
  public bool SetAside { get; init; }

  /// <summary>False while the file copy is missing, replaced, damaged or not connected.</summary>
  public bool Present { get; init; } = true;

  public CopyTime? Time { get; init; }

  public CopyPosition? Position { get; init; }

  public string? Make { get; init; }

  public string? Model { get; init; }

  public string? Lens { get; init; }

  /// <summary>A camera time: recorded by a camera (not a file name, folder or file date), not a stand-in, in a file from a camera.</summary>
  public bool HasCameraTime => Time is { Source: CopyTimeSource.Camera, IsStandIn: false } && Origin == CopyOrigin.Camera;

  public bool CanShow => Role is not FileCopyRole.MotionClip;
}

public enum CanonicalCopyChooser
{
  User,
  ShowScore,
}

/// <summary>
/// The canonical copy of a minnex item and the file copy shown now: the canonical copy, or, while it is not present,
/// the best present copy, so its pixels return when the file does.
/// </summary>
public sealed record CanonicalCopyChoice(string CanonicalFileCopyId, CanonicalCopyChooser ChosenBy, string ShownFileCopyId);

/// <summary>Which file copy shows the photo.</summary>
public static class CanonicalCopies
{
  /// <summary>
  /// The user's choice wins (kept even when the user later set that file aside). A Live Photo clip is never chosen.
  /// Otherwise, among the scored copies that are not set aside (or all scored copies when every one is set aside),
  /// the highest score wins, breaking ties by earliest found order then lowest file copy id. When no copy is scored,
  /// the first showable copy in score order wins. While the visual copy is not present, the highest-scoring present
  /// copy that is not set aside (else the highest-scoring present copy) shows until it returns.
  /// </summary>
  public static CanonicalCopyChoice Choose(
      IReadOnlyList<FileCopyValues> copies,
      IReadOnlyDictionary<string, double> scores,
      string? userChoice = null)
  {
    ArgumentNullException.ThrowIfNull(copies);
    ArgumentNullException.ThrowIfNull(scores);
    var showable = copies.Where(copy => copy.CanShow).ToArray();
    if (showable.Length == 0)
    {
      throw new ArgumentException("A minnex item needs a still file copy to show it.", nameof(copies));
    }

    var chosen = userChoice is null ? null : showable.FirstOrDefault(copy => copy.FileCopyId == userChoice);
    FileCopyValues canonical;
    if (chosen is not null)
    {
      canonical = chosen;
    }
    else
    {
      var scored = showable.Where(copy => scores.ContainsKey(copy.FileCopyId)).ToArray();
      if (scored.Length > 0)
      {
        var pool = scored.Any(copy => !copy.SetAside) ? scored.Where(copy => !copy.SetAside).ToArray() : scored;
        canonical = ScoreOrder(pool, scores)[0];
      }
      else
      {
        var pool = showable.Any(copy => !copy.SetAside) ? showable.Where(copy => !copy.SetAside).ToArray() : showable;
        canonical = ScoreOrder(pool, scores)[0];
      }
    }

    var shown = canonical.Present
            ? canonical
            : ScoreOrder(showable.Where(copy => copy.Present && !copy.SetAside).ToArray(), scores).FirstOrDefault()
                ?? ScoreOrder(showable.Where(copy => copy.Present).ToArray(), scores).FirstOrDefault()
                ?? canonical;
    return new CanonicalCopyChoice(canonical.FileCopyId, chosen is null ? CanonicalCopyChooser.ShowScore : CanonicalCopyChooser.User, shown.FileCopyId);
  }

  /// <summary>File copies in the order the compare view lists them: the shown copy first, then showable copies, then others, each group in score order.</summary>
  public static IReadOnlyList<FileCopyValues> ListOrder(
      IReadOnlyList<FileCopyValues> copies,
      string shownFileCopyId,
      IReadOnlyDictionary<string, double> scores)
  {
    ArgumentNullException.ThrowIfNull(copies);
    ArgumentNullException.ThrowIfNull(scores);
    return copies
        .OrderBy(copy => copy.FileCopyId == shownFileCopyId ? 0 : copy.CanShow ? 1 : 2)
        .ThenBy(copy => scores.ContainsKey(copy.FileCopyId) ? 0 : 1)
        .ThenByDescending(copy => scores.TryGetValue(copy.FileCopyId, out var score) ? score : 0d)
        .ThenBy(copy => copy.FoundOrder)
        .ThenBy(copy => copy.FileCopyId, StringComparer.Ordinal)
        .ToArray();
  }

  /// <summary>
  /// Copies with a score first, highest score first; then copies without a score; within each group,
  /// the lower found order, then the lower file copy id.
  /// </summary>
  public static IReadOnlyList<FileCopyValues> ScoreOrder(
      IReadOnlyList<FileCopyValues> copies,
      IReadOnlyDictionary<string, double> scores)
  {
    ArgumentNullException.ThrowIfNull(copies);
    ArgumentNullException.ThrowIfNull(scores);
    return copies
        .OrderBy(copy => scores.ContainsKey(copy.FileCopyId) ? 0 : 1)
        .ThenByDescending(copy => scores.TryGetValue(copy.FileCopyId, out var score) ? score : 0d)
        .ThenBy(copy => copy.FoundOrder)
        .ThenBy(copy => copy.FileCopyId, StringComparer.Ordinal)
        .ToArray();
  }

  /// <summary>The first copy with <see cref="FileCopyValues.CanShow"/> in score order, or null when none can show.</summary>
  public static string? ScorePick(
      IReadOnlyList<FileCopyValues> candidates,
      IReadOnlyDictionary<string, double> scores)
  {
    ArgumentNullException.ThrowIfNull(candidates);
    ArgumentNullException.ThrowIfNull(scores);
    return ScoreOrder(candidates, scores).FirstOrDefault(copy => copy.CanShow)?.FileCopyId;
  }
}

/// <summary>How a merged value was chosen.</summary>
public enum CopyMergeRule
{
  /// <summary>The first precise position: the camera-time copies, then the others by show score.</summary>
  PrecisePosition,

  /// <summary>Only stand-in positions: a camera-time copy's, else the first by show score.</summary>
  StandInPosition,

  /// <summary>Make and model from the copy with the longest model, the lens from the copy with the longest lens.</summary>
  MostSpecificCamera,
}

/// <summary>A merged value and the file copy that gave it.</summary>
public sealed record CopyMergedValue<T>(T Value, string FromFileCopyId, CopyMergeRule Rule);

/// <summary>The camera of a minnex item: make and model from one copy, the lens from the copy with the most specific lens.</summary>
public sealed record CopyMergedCamera(string? Make, string Model, string? Lens, string? LensFromFileCopyId);

/// <summary>The position and camera a minnex item takes from its file copies, each with the file copy it came from.</summary>
public sealed record MergedCopyValues(
        CopyMergedValue<CopyPosition>? Position,
        CopyMergedValue<CopyMergedCamera>? Camera);

/// <summary>
/// The position and camera a minnex item takes from its file copies; its capture time is the oldest trustworthy one
/// (<see cref="CopyCaptureTimes"/>). Each file copy keeps its own values; the item takes each value from the copy
/// that has it best, and the file that shows the item has no say. The pool is the file copies not set aside, or all of
/// them when every one is set aside; of copies equal for a value, the first by show score gives it.
/// </summary>
public static class FileCopyMerge
{
  public static MergedCopyValues Merge(IReadOnlyList<FileCopyValues> copies, IReadOnlyDictionary<string, double> scores)
  {
    ArgumentNullException.ThrowIfNull(copies);
    ArgumentNullException.ThrowIfNull(scores);
    var pool = copies.Any(copy => !copy.SetAside) ? copies.Where(copy => !copy.SetAside).ToArray() : copies.ToArray();
    var ordered = CanonicalCopies.ScoreOrder(pool, scores);
    var cameraTimes = pool
            .Where(copy => copy.HasCameraTime)
            .OrderByDescending(copy => copy.Time!.FractionDigits is not null)
            .ThenBy(copy => copy.Time!.Local)
            .ThenBy(copy => copy.FileCopyId, StringComparer.Ordinal)
            .ToArray();
    return new MergedCopyValues(MergePosition(ordered, cameraTimes), MergeCamera(ordered));
  }

  private static CopyMergedValue<CopyPosition>? MergePosition(IReadOnlyList<FileCopyValues> ordered, FileCopyValues[] cameraTimes)
  {
    var lookOrder = new List<FileCopyValues>(cameraTimes);
    lookOrder.AddRange(ordered.Where(copy => !lookOrder.Contains(copy)));
    var precise = lookOrder.FirstOrDefault(copy => copy.Position is { IsStandIn: false });
    if (precise is not null)
    {
      return new CopyMergedValue<CopyPosition>(precise.Position!.Value, precise.FileCopyId, CopyMergeRule.PrecisePosition);
    }

    var standIn = lookOrder.FirstOrDefault(copy => copy.Position is not null);
    return standIn is null ? null : new CopyMergedValue<CopyPosition>(standIn.Position!.Value, standIn.FileCopyId, CopyMergeRule.StandInPosition);
  }

  /// <summary>
  /// Make and model as one from the copy with the longest model, the lens from the copy with the longest lens; of equal
  /// lengths the first in <paramref name="ordered"/>. Null when no copy has a model.
  /// </summary>
  private static CopyMergedValue<CopyMergedCamera>? MergeCamera(IReadOnlyList<FileCopyValues> ordered)
  {
    var giver = MostSpecific(ordered, copy => copy.Model);
    if (giver is null)
    {
      return null;
    }

    var lensFrom = MostSpecific(ordered, copy => copy.Lens);
    return new CopyMergedValue<CopyMergedCamera>(
            new CopyMergedCamera(giver.Make, giver.Model!, lensFrom?.Lens, lensFrom?.FileCopyId),
            giver.FileCopyId,
            CopyMergeRule.MostSpecificCamera);
  }

  /// <summary>The copy with the longest non-empty text, the first of equal lengths; null when none has one.</summary>
  private static FileCopyValues? MostSpecific(IReadOnlyList<FileCopyValues> ordered, Func<FileCopyValues, string?> text)
  {
    FileCopyValues? best = null;
    foreach (var copy in ordered)
    {
      if (!string.IsNullOrWhiteSpace(text(copy)) && (best is null || text(copy)!.Length > text(best)!.Length))
      {
        best = copy;
      }
    }

    return best;
  }
}
