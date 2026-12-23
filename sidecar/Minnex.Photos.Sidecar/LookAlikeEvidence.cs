namespace Minnex.Photos.Sidecar;

/// <summary>What look-alike evidence reads of a minnex item.</summary>
/// <param name="Day">The date part of its capture time, when it has one.</param>
/// <param name="PixelArea">Width × height of its canonical copy.</param>
/// <param name="SharpnessPercentile">Its sharpness percentile from the current reference statistics.</param>
public sealed record LookAlikeItem(string MinnexItemId, DateOnly? Day, long PixelArea, double? SharpnessPercentile);

/// <summary>A similar item of a minnex item and its cosine.</summary>
public readonly record struct LookAlikeNeighbor(string MinnexItemId, float Cosine);

/// <summary>
/// Look-alike evidence of one minnex item for Tidy: its look-alikes, the bigger item it is a smaller copy of, and the
/// sharp item of the same day it is a blurred twin of.
/// </summary>
public sealed record LookAlikeFacts(IReadOnlyList<LookAlikeNeighbor> LookAlikes, string? SmallerCopyOf, string? BlurredTwinOf);

/// <summary>
/// Evidence Tidy needs from the similar-items lists. Look-alikes stay separate minnex items; they only lend evidence.
/// </summary>
public static class LookAlikeEvidence
{
  public const float LookAlikeCosine = 0.85f;
  public const float SmallerCopyCosine = 0.97f;
  public const float BlurredTwinCosine = 0.90f;
  public const double BlurredPercentile = 8;
  public const double SharpPercentile = 50;

  /// <param name="item">The minnex item.</param>
  /// <param name="similar">Its similar items, nearest first.</param>
  /// <param name="items">The other minnex items by id; similar items it does not hold are skipped.</param>
  public static LookAlikeFacts For(LookAlikeItem item, IReadOnlyList<LookAlikeNeighbor> similar, IReadOnlyDictionary<string, LookAlikeItem> items)
  {
    ArgumentNullException.ThrowIfNull(item);
    ArgumentNullException.ThrowIfNull(similar);
    ArgumentNullException.ThrowIfNull(items);
    var lookAlikes = similar.Where(other => other.Cosine >= LookAlikeCosine && items.ContainsKey(other.MinnexItemId)).ToArray();
    string? smallerCopyOf = null;
    string? blurredTwinOf = null;
    foreach (var lookAlike in lookAlikes)
    {
      var other = items[lookAlike.MinnexItemId];

      // A smaller copy: nearly the same picture, and the other item has at least twice the pixels.
      if (smallerCopyOf is null && item.PixelArea > 0 && lookAlike.Cosine >= SmallerCopyCosine && other.PixelArea >= 2 * item.PixelArea)
      {
        smallerCopyOf = other.MinnexItemId;
      }

      // Blurred, with a sharp look-alike taken the same day.
      if (blurredTwinOf is null
              && item.SharpnessPercentile <= BlurredPercentile
              && item.Day is not null
              && lookAlike.Cosine >= BlurredTwinCosine
              && other.SharpnessPercentile >= SharpPercentile
              && other.Day == item.Day)
      {
        blurredTwinOf = other.MinnexItemId;
      }
    }

    return new LookAlikeFacts(lookAlikes, smallerCopyOf, blurredTwinOf);
  }
}
