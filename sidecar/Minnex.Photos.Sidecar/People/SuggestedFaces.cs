using System.Runtime.CompilerServices;
using Minnex.Photos.Sidecar.People;

namespace Minnex.Photos.Sidecar;

/// <summary>The faces that may be one person, as "Is this…?" counts them, with folded tiles and lead preview slice.</summary>
/// <param name="FaceCount">The faces, twins counted apart.</param>
/// <param name="TileCount">The faces with twins folded: what the review shows.</param>
/// <param name="ItemCount">The minnex items the faces are in.</param>
/// <param name="Lead">The first tiles, strongest first; a tile's first face stands for its twins.</param>
/// <param name="Tiles">All folded tiles in review order, strongest first.</param>
internal sealed record PersonSuggestedFaces(
    int FaceCount,
    int TileCount,
    int ItemCount,
    IReadOnlyList<int[]> Lead,
    IReadOnlyList<int[]> Tiles);

/// <summary>
/// The faces that may be each person, worked out once per version of the people views: the faces suggested one by
/// one as them, strongest first, then the faces of the unknown groups that are clearly them. The same faces as
/// <see cref="PersonFaceReview.SuggestedFacesFor"/> gives for one person and <c>people.suggestions</c> shows: never a face
/// with an owner or a copy of one, never one the user said is not them, never one in a minnex item where the person
/// already has a face, and never one in a photo veiled for them. One pass over the faces answers for everyone, so many
/// people's previews cost one read. A group with a face offered as someone you can see is asked about as them, and
/// not in "Who is this?".
/// </summary>
internal sealed class SuggestedFaces
{
  /// <summary>How many tiles a person keeps for a preview.</summary>
  public const int LeadTiles = 8;

  private static readonly ConditionalWeakTable<PeopleViews, Lazy<SuggestedFaces>> Made = new();

  private readonly Dictionary<int, PersonSuggestedFaces> byPerson;

  /// <summary>The keys of the unknown groups with a face offered as a person you can see.</summary>
  private readonly HashSet<int> offeredGroups = new();

  private SuggestedFaces(PeopleGeneration generation, PeopleViews view)
  {
    var session = generation.Session;
    var persons = generation.Persons.Count;
    var one = new List<int>?[persons];
    for (var face = 0; face < session.SuggestionPerson.Length; face++)
    {
      var person = session.SuggestionPerson[face];
      if (person >= 0 && person < persons)
      {
        (one[person] ??= new List<int>()).Add(face);
      }
    }

    // The group owners are worked out once per view and kept there, so "Who is this?" reads the same answers.
    session.Averages.Settle();
    var listings = view.Listings;
    var owners = new GroupOwner?[listings.Count];
    Parallel.For(0, listings.Count, index => owners[index] = view.OwnerOf(listings[index]));
    var grouped = new List<UnknownGroupListing>?[persons];
    for (var index = 0; index < listings.Count; index++)
    {
      if (owners[index] is { } owner && owner.Person >= 0 && owner.Person < persons)
      {
        (grouped[owner.Person] ??= new List<UnknownGroupListing>()).Add(listings[index]);
      }
    }

    var found = new PersonSuggestedFaces?[persons];
    var offeredFaces = new List<int>?[persons];
    var offeredKeys = new List<int>?[persons];
    Parallel.For(0, persons, person =>
    {
      if (one[person] is null && grouped[person] is null)
      {
        return;
      }

      var suggested = one[person] ?? new List<int>();
      var unit = new float[FaceEmbeddingMatrix.Dimensions];
      var confidences = new Dictionary<int, float>(suggested.Count);
      foreach (var face in suggested)
      {
        confidences[face] = session.SuggestionConfidence(face, person, unit);
      }

      suggested.Sort((a, b) =>
      {
        var order = confidences[b].CompareTo(confidences[a]);
        if (order != 0)
        {
          return order;
        }

        var scoreOrder = session.SuggestionScore[b].CompareTo(session.SuggestionScore[a]);
        return scoreOrder != 0 ? scoreOrder : a.CompareTo(b);
      });
      var offered = new Dictionary<int, bool>();
      var faces = new List<int>();
      bool Offer(int face, bool fromGroup)
      {
        if (offered.TryGetValue(face, out var known))
        {
          return known;
        }

        var offer = MayBe(generation, view, face, person)
            && !session.IsFaced(session.Faces.Item[face], person)
            && (!fromGroup || session.PassesGroupSuggestionGate(face, person));
        offered[face] = offer;
        if (offer)
        {
          faces.Add(face);
        }

        return offer;
      }

      foreach (var face in suggested)
      {
        Offer(face, fromGroup: false);
      }

      foreach (var listing in grouped[person] ?? new List<UnknownGroupListing>())
      {
        var any = false;
        foreach (var face in listing.ReviewOrder)
        {
          any |= Offer(face, fromGroup: true);
        }

        if (any)
        {
          (offeredKeys[person] ??= new List<int>()).Add(listing.Group.Key);
        }
      }

      if (faces.Count > 0)
      {
        found[person] = Fold(generation, faces);
        offeredFaces[person] = faces;
      }
    });

    byPerson = new Dictionary<int, PersonSuggestedFaces>();
    var toConfirm = new HashSet<int>();
    for (var person = 0; person < persons; person++)
    {
      if (found[person] is { } entry)
      {
        byPerson[person] = entry;
      }

      // A pet you can see is asked about as a person you can see is.
      if (generation.Person(person) is { Exists: true, Hidden: false } shown && (shown.Active || shown.IsPet))
      {
        offeredGroups.UnionWith(offeredKeys[person] ?? new List<int>());
        toConfirm.UnionWith(offeredFaces[person] ?? new List<int>());
      }
    }

    FacesToConfirm = toConfirm.Count;
  }

  /// <summary>The persons with faces that may be them.</summary>
  public IEnumerable<int> Persons => byPerson.Keys;

  /// <summary>The faces offered as someone you can see, each once: the faces "Is this…?" asks about.</summary>
  public int FacesToConfirm { get; }

  /// <summary>Whether a face of the group is offered as someone you can see: "Is this…?" asks about it, as them.</summary>
  public bool Offers(UnknownGroupListing listing) => offeredGroups.Contains(listing.Group.Key);

  /// <summary>
  /// Whether a face may be offered as the person, apart from whether the person already has a face in its minnex item:
  /// a face with no owner, not a copy of an owned face, not one the user said is not them, and not in a photo veiled
  /// for them.
  /// </summary>
  public static bool MayBe(PeopleGeneration generation, PeopleViews view, int face, int person)
  {
    var session = generation.Session;
    var item = session.Faces.Item[face];
    return session.Owner[face] < 0 && !session.IsCopyOfOwnedFace(face) && !session.Intents.IsRejected(face, person)
        && !view.IsVeiledFor(generation, item, person) && view.HasPicture(item);
  }

  /// <summary>The suggested faces of the views, worked out on the first ask and kept as long as the views.</summary>
  public static SuggestedFaces Of(PeopleGeneration generation, PeopleViews view) =>
      Made.GetValue(view, held => new Lazy<SuggestedFaces>(() => new SuggestedFaces(generation, held))).Value;

  /// <summary>The faces that may be the person; none when no face may be them.</summary>
  public PersonSuggestedFaces For(int person) =>
      byPerson.TryGetValue(person, out var entry) ? entry : new PersonSuggestedFaces(0, 0, 0, Array.Empty<int[]>(), Array.Empty<int[]>());

  /// <summary>Faces folded into tiles by twin set, in the order given, keeping the counts, lead preview slice, and full tile order.</summary>
  private static PersonSuggestedFaces Fold(PeopleGeneration generation, List<int> faces)
  {
    var items = new HashSet<int>();
    var tiles = new List<List<int>>();
    var tileOf = new Dictionary<int, int>();
    foreach (var face in faces)
    {
      items.Add(generation.Session.Faces.Item[face]);
      var set = generation.TwinSet.Length > face ? generation.TwinSet[face] : face;
      if (tileOf.TryGetValue(set, out var at))
      {
        tiles[at].Add(face);
      }
      else
      {
        tileOf[set] = tiles.Count;
        tiles.Add(new List<int> { face });
      }
    }

    var folded = tiles.Select(tile => tile.ToArray()).ToList();
    var lead = folded.Count <= LeadTiles ? folded : folded.GetRange(0, LeadTiles);
    return new PersonSuggestedFaces(faces.Count, folded.Count, items.Count, lead, folded);
  }
}
