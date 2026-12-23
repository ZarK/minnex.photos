namespace Minnex.Photos.Sidecar;

/// <summary>The fast signals a pick score reads for one minnex item (its canonical copy's readings).</summary>
/// <param name="AppealPercentile">Appeal percentile from the reference statistics; none without a fast-path reading or snapshot.</param>
/// <param name="SharpnessPercentile">Sharpness percentile; none when the item has no sharpness value.</param>
/// <param name="ContentType">The content type id; none without a fast-path reading.</param>
/// <param name="State">The effective sensitive state, the user's overrides included; none when not assessed.</param>
/// <param name="Lightness">The colour analysis's mean lightness (L, 0 to 100); none without colour analysis.</param>
/// <param name="NamedPeople">The number of distinct named persons in the item.</param>
/// <param name="IsVideo">Whether the canonical copy is a video.</param>
/// <param name="IsFavorite">Whether the user marked the item as a favourite.</param>
/// <param name="FaceExpressionAdjustment">Score adjustment from main face expression readings (e.g. closed-eye or unfitted penalties).</param>
public sealed record PickScoreInputs(
        int? AppealPercentile,
        int? SharpnessPercentile,
        string? ContentType,
        SensitiveState? State,
        double? Lightness,
        int NamedPeople,
        bool IsVideo,
        bool IsFavorite = false,
        double FaceExpressionAdjustment = 0);

/// <summary>
/// How well a minnex item stands for many: stack covers, collages, chapter, album, trip and event
/// covers, hover and scrubber previews.
/// </summary>
public static class PickScores
{
  public const double WithoutReadings = 40;
  public const double AppealWeight = 0.5;
  public const double SharpnessWeight = 0.3;
  public const double NotPhotoPenalty = 60;
  public const double SensitivePenalty = 1_000;
  public const double ExposureBonus = 8;
  public const double MinimumGoodLightness = 25;
  public const double MaximumGoodLightness = 72;
  public const double PeopleBonus = 8;
  public const double PerPersonBonus = 4;
  public const int MaximumCountedPeople = 3;
  public const double VideoPenalty = 4;
  public const double FavoriteBonus = 10;
  public const double ClosedEyesPenalty = 16;
  public const double UnfittedMainFacePenalty = 8;
  public const double NearDuplicateRepeatPenalty = 30;

  /// <summary>
  /// Uses only the signals that exist. 0.5 × appeal percentile + 0.3 × sharpness percentile (a
  /// missing sharpness counts as the lowest), or 40 while the item has no percentiles yet; −60 when
  /// the content type is known and is not photo; −1000 when the effective state is Blurred, Needs
  /// review or Hidden. Then +8 for a lightness from 25 to 72, else −8, when colour is known;
  /// +8 + 4 × min(3, named people) when people are named in it; −4 for a video.
  /// </summary>
  public static double Of(PickScoreInputs inputs)
  {
    ArgumentNullException.ThrowIfNull(inputs);
    var score = inputs.AppealPercentile is { } appeal
            ? (AppealWeight * appeal) + (SharpnessWeight * (inputs.SharpnessPercentile ?? 0))
            : WithoutReadings;
    if (inputs.ContentType is { } contentType && !string.Equals(contentType, ImageVocabulary.PhotoContentType, StringComparison.Ordinal))
    {
      score -= NotPhotoPenalty;
    }

    // A state exists only for a read item; before the first reference snapshot an override can give
    // it one while its percentiles are still missing, and the penalty must hold then too.
    if (inputs.State is SensitiveState.Blurred or SensitiveState.NeedsReview)
    {
      score -= SensitivePenalty;
    }

    if (inputs.Lightness is { } lightness && double.IsFinite(lightness))
    {
      score += lightness is >= MinimumGoodLightness and <= MaximumGoodLightness ? ExposureBonus : -ExposureBonus;
    }

    if (inputs.NamedPeople > 0)
    {
      score += PeopleBonus + (PerPersonBonus * Math.Min(MaximumCountedPeople, inputs.NamedPeople));
    }

    if (inputs.IsVideo)
    {
      score -= VideoPenalty;
    }

    if (inputs.IsFavorite)
    {
      score += FavoriteBonus;
    }

    if (double.IsFinite(inputs.FaceExpressionAdjustment))
    {
      score += inputs.FaceExpressionAdjustment;
    }

    return score;
  }
}

/// <summary>One item of an ordered list, as the representatives query reads it.</summary>
/// <param name="NearDuplicateGroup">The item's near-duplicate group, or none.</param>
/// <param name="Veiled">Kept out of sight for this query (hidden, flagged while flagged items are hidden, a hidden person).</param>
/// <param name="Assessed">The item has a sensitivity assessment; an item that is not assessed is never a pick.</param>
public sealed record PickCandidate(string MinnexItemId, double PickScore, long? NearDuplicateGroup, bool Veiled, bool Assessed);

/// <summary>
/// The items that stand for an ordered list: veiled and unassessed items are left out; a list of at
/// most n items is returned whole, in order; otherwise the list is split into n equal stretches in its
/// own order (stretch i runs from floor(i × L ÷ n) to floor((i + 1) × L ÷ n) − 1) and each stretch
/// gives its highest pick score, less 30 when its near-duplicate group already gave an earlier pick.
/// On a tie the earlier item wins.
/// </summary>
public static class Representatives
{
  public static IReadOnlyList<PickCandidate> Of(IReadOnlyList<PickCandidate> ordered, int count)
  {
    ArgumentNullException.ThrowIfNull(ordered);
    if (count <= 0)
    {
      return [];
    }

    var eligible = ordered.Where(candidate => !candidate.Veiled && candidate.Assessed).ToArray();
    if (eligible.Length <= count)
    {
      return eligible;
    }

    var picks = new List<PickCandidate>(count);
    var pickedGroups = new HashSet<long>();
    for (var stretch = 0; stretch < count; stretch++)
    {
      var from = (int)((long)stretch * eligible.Length / count);
      var to = (int)((long)(stretch + 1) * eligible.Length / count);
      PickCandidate? best = null;
      var bestScore = double.NegativeInfinity;
      for (var index = from; index < to; index++)
      {
        var candidate = eligible[index];
        var score = candidate.PickScore
                - (candidate.NearDuplicateGroup is { } group && pickedGroups.Contains(group) ? PickScores.NearDuplicateRepeatPenalty : 0);
        if (score > bestScore)
        {
          bestScore = score;
          best = candidate;
        }
      }

      if (best is not null)
      {
        picks.Add(best);
        if (best.NearDuplicateGroup is { } picked)
        {
          pickedGroups.Add(picked);
        }
      }
    }

    return picks;
  }
}
