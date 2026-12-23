namespace Minnex.Photos.Sidecar;

/// <summary>
/// The scores from which the engine matches an animal in a photo with a pet, per species. They were measured on public
/// pictures of 20 cats and dogs (10 cats and 10 dogs, 10 to 14 pictures each), with the first 5 pictures of each one that
/// show one animal of its species taken as the ones the user put with its pet; every other animal was scored as the
/// learning sweep scores it, and also once as an animal whose pet is not in the library (a stranger), whose match with
/// another pet counts as wrong. They are not guesses: <c>PetModelTests</c> measures them again and fails when a change to
/// the models or the scoring moves them. A crop matches its best pet when the score reaches <see cref="Set.High"/>
/// and the best pet leads the second by <see cref="Set.Margin"/>; it is offered for review from <see cref="Set.Low"/>; crops
/// that match or are offered for no pet are grouped when they are as alike as <see cref="Set.Link"/>. High is the lowest
/// score from which, with strangers counted, matches are right at least 95% of the time and the scores a step either side
/// stay close to it; low is where the crops offered are right more often than not while most crops of known pets still
/// reach the review; link is the lowest similarity from which groups of crops with no pet are of one animal.
/// </summary>
internal static class PetThresholds
{
  /// <summary>Thresholds of one species.</summary>
  /// <param name="High">The score from which a crop is matched.</param>
  /// <param name="Margin">How far the best pet leads the second pet for a crop to be matched.</param>
  /// <param name="Low">The score from which a crop is offered to the user to review.</param>
  /// <param name="Link">The similarity from which two crops that match no pet are one group.</param>
  public sealed record Set(double High, double Margin, double Low, double Link);

  public static Set Cat { get; } = new(0.66, 0.03, 0.50, 0.75);

  public static Set Dog { get; } = new(0.58, 0.02, 0.45, 0.65);

  /// <summary>Pets a crop is matched with need at least this many reference crops.</summary>
  public const int MinimumReferences = 2;

  /// <summary>The reference crops a score is the mean of the best similarities to.</summary>
  public const int ScoredReferences = 3;

  /// <summary>Groups of crops that match no pet have at least this many crops, from at least <see cref="MinimumGroupPhotos"/> photos.</summary>
  public const int MinimumGroupCrops = 3;

  public const int MinimumGroupPhotos = 2;

  /// <summary>The thresholds of a species ("cat" or "dog").</summary>
  public static Set For(string species) => species switch
  {
    "cat" => Cat,
    "dog" => Dog,
    _ => throw new ArgumentOutOfRangeException(nameof(species), species, "Only cats and dogs are matched."),
  };
}
