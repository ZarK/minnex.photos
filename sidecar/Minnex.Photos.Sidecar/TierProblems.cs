namespace Minnex.Photos.Sidecar;

/// <summary>
/// Why a model stage could not read the stored tier of a minnex item: the fixed sentence stored with the failed read and
/// given as the failure of the item. A sentence holds no file path and no decoder text. A problem of
/// <see cref="Final"/> lasts as long as the tier does: the photo is not asked for again until its tier changes
/// (<see cref="UncheckedPhotos"/>). The other problems pass, and the photo is asked for again at the next engine start.
/// </summary>
internal static class TierProblems
{
  /// <summary>The tier's file is there and the decoder cannot open it: it is empty, cut short or not a picture.</summary>
  public const string Unreadable = "The medium tier could not be decoded";

  /// <summary>The tier's file is not there or cannot be read now: it is gone, or its drive is offline.</summary>
  public const string Unreachable = "The medium tier's file could not be reached";

  /// <summary>The sensitivity detector read the tier and its answer is not a number.</summary>
  public const string NoNumber = "The detector gave no number for the medium tier";

  /// <summary>The problems that last as long as the tier does.</summary>
  public static IReadOnlyList<string> Final { get; } = new[] { Unreadable, NoNumber };

  /// <summary>The problem of a tier whose decode threw <paramref name="exception"/>.</summary>
  public static string Of(string tierPath, Exception exception) =>
      exception is IOException or UnauthorizedAccessException || !File.Exists(tierPath) ? Unreachable : Unreadable;
}

/// <summary>
/// The kinds of failure a step of a work tells for its failed photos (<see cref="EngineWork.Detail"/>), from the
/// failure stored with each photo. A kind is a fixed name: no stored failure text, which may hold a file path, leaves
/// the engine through it.
/// </summary>
internal static class StepFailureKinds
{
  public const string PreviewUnreadable = "preview_unreadable";
  public const string PreviewUnreachable = "preview_unreachable";
  public const string NoReading = "no_reading";
  public const string Other = "other";

  public static string Of(string? failure) => failure switch
  {
    TierProblems.Unreadable => PreviewUnreadable,
    TierProblems.Unreachable => PreviewUnreachable,
    TierProblems.NoNumber => NoReading,
    _ => Other,
  };
}
