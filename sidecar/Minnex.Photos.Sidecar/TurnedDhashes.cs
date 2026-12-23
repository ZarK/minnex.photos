using NetVips;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The dHashes of a picture turned a quarter, a half and three quarters clockwise, computed from the same decoded
/// still and with the same normalization as its own dHash. A copy that was turned has its original's dHash among
/// them, so the dHash index finds it, where its image embedding often does not.
/// </summary>
public static class TurnedDhashes
{
  public static IReadOnlyList<long> From(Image source, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(source);
    // Decoded once: the three turns read the upright picture from memory, not the file again.
    using var oriented = source.Autorot();
    using var upright = oriented.CopyMemory();
    var hashes = new long[3];
    for (var turn = 0; turn < 3; turn++)
    {
      using var turned = turn switch
      {
        0 => upright.Rot90(),
        1 => upright.Rot180(),
        _ => upright.Rot270(),
      };
      hashes[turn] = PerceptualHash.ComputeDhash(PerceptualPixels.DhashPixels(turned, cancellationToken));
    }

    return hashes;
  }
}
