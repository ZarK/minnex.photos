namespace Minnex.Photos.Sidecar.People;

/// <summary>
/// The naming counts of the People page heading and set-aside strip that follow the faces alone, over every learning
/// set, with the part of the two set-aside counts that are animals' faces; the groups to name and the faces to confirm
/// follow what is in sight as well, and are counted with the views.
/// </summary>
public sealed record NamingCounts(
        int AutomaticallyNamedFaces,
        int SetAsideByUser,
        int SetAsideAsLookAlikes,
        int SetAsideAnimalsByUser = 0,
        int SetAsideAnimalsAsLookAlikes = 0);

/// <summary>
/// One person's face counts: tiles on the Faces tab (twins folded), tiles in the Look again band, and the faces that
/// may be them with the minnex items those are in that the person is not in yet (the suggestion bar).
/// </summary>
public sealed record PersonFaceCounts(int FaceTiles, int LookAgainTiles, int SuggestedFaces, int SuggestedItems);

public static class NamingSummary
{
  /// <summary>Counts faces, not tiles.</summary>
  public static NamingCounts Count(FaceLearningSession session)
  {
    var automatic = 0;
    var byUser = 0;
    var lookAlikes = 0;
    var animalsByUser = 0;
    var animalsLookAlikes = 0;
    for (var face = 0; face < session.Owner.Length; face++)
    {
      var animal = session.Faces.SetOf(face) != FaceSetKind.Person;
      if (session.Owner[face] >= 0 && session.OwnerSource[face] == FaceOwnerSource.Automatic)
      {
        automatic++;
      }

      if (session.Intents.Answer[face] == FaceAnswer.SetAside)
      {
        byUser++;
        animalsByUser += animal ? 1 : 0;
      }

      if (session.IsLookAlikeSetAside(face))
      {
        lookAlikes++;
        animalsLookAlikes += animal ? 1 : 0;
      }
    }

    return new NamingCounts(automatic, byUser, lookAlikes, animalsByUser, animalsLookAlikes);
  }

  /// <summary>
  /// A person's counts. Tiles fold twins (the twin set per face, <see cref="FaceTwins.Find"/>); a tile is in Look
  /// again when its first face is. Listings and group owners worked out once per regrouping can be passed in.
  /// </summary>
  public static PersonFaceCounts ForPerson(
          FaceLearningSession session,
          int person,
          IReadOnlyList<int> twinSets,
          IReadOnlyList<FaceFit>? fits = null,
          IReadOnlyList<UnknownGroupListing>? listings = null,
          IReadOnlyList<GroupOwner>? groupOwners = null)
  {
    fits ??= PersonFaceReview.FitOf(session, person);
    var tiles = new HashSet<int>();
    var lookAgain = new HashSet<int>();
    foreach (var fit in fits.OrderBy(fit => fit.Face))
    {
      if (tiles.Add(twinSets[fit.Face]) && fit.Band == FaceFitBand.LookAgain)
      {
        lookAgain.Add(twinSets[fit.Face]);
      }
    }

    var suggested = PersonFaceReview.SuggestedFacesFor(session, person, listings, groupOwners);
    return new PersonFaceCounts(tiles.Count, lookAgain.Count, suggested.Count, ItemsWithout(session, person, suggested));
  }

  /// <summary>
  /// How many minnex items the faces are in that the person is not in yet: a face that may be them can be in a minnex
  /// item the files tag them in, which has them already.
  /// </summary>
  public static int ItemsWithout(FaceLearningSession session, int person, IEnumerable<int> faces) =>
      faces.Select(face => session.Faces.Item[face]).Where(item => !session.IsPresent(item, person)).Distinct().Count();
}
