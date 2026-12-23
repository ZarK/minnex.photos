using System.Numerics.Tensors;

namespace Minnex.Photos.Sidecar.People;

/// <summary>The band a face is shown in on its person's Faces tab.</summary>
public enum FaceFitBand : byte
{
  /// <summary>Least like the person (under 0.40), or more like someone else.</summary>
  LookAgain = 0,

  /// <summary>Alike, but not clearly (0.40 to 0.55).</summary>
  Probably = 1,

  /// <summary>Named automatically.</summary>
  NamedForYou = 2,

  /// <summary>Clearly the person (0.55 or more), or the user's own answer.</summary>
  Sure = 3,
}

/// <summary>
/// How well one face fits its person: likeness to the person's other current faces, the person it looks more like
/// (or −1) and that likeness, and its band.
/// </summary>
public readonly record struct FaceFit(int Face, float Likeness, int OtherPerson, float OtherLikeness, FaceFitBand Band);

/// <summary>An unknown group that is clearly one named person.</summary>
public readonly record struct GroupOwner(int GroupKey, int Person, float Likeness, float Margin);

/// <summary>Average faces, fit bands, group owners and the faces that may be a person.</summary>
public static class PersonFaceReview
{
  public const float SureLikeness = 0.55f;
  public const float LookAgainBelow = 0.40f;
  public const float GroupOwnerLikeness = 0.45f;
  public const float GroupOwnerMargin = 0.08f;
  private const int D = FaceEmbeddingMatrix.Dimensions;

  /// <summary>
  /// The fit of each face a person now owns (user answers, metadata names and automatic names alike). A face's own
  /// likeness is its cosine with the normalised sum of the person's other current faces (1 when it is the only face).
  /// Below 0.55, every other person's average face (reference faces only) is compared; when the best is higher, the
  /// face looks more like that person. The user's own answer decides the band first (Sure), then low likeness (under
  /// 0.40) or looking more like someone else (Look again, including automatic names), then an automatic name (Named for
  /// you), then Probably under 0.55, else Sure.
  /// </summary>
  public static IReadOnlyList<FaceFit> FitOf(FaceLearningSession session, int person)
  {
    var faces = new List<int>();
    for (var face = 0; face < session.Owner.Length; face++)
    {
      if (session.Owner[face] == person)
      {
        faces.Add(face);
      }
    }

    return FitOf(session, person, faces);
  }

  /// <summary><see cref="FitOf(FaceLearningSession, int)"/> for the faces the person owns now, found by the caller.</summary>
  public static IReadOnlyList<FaceFit> FitOf(FaceLearningSession session, int person, IReadOnlyList<int> faces)
  {
    if (faces.Count == 0)
    {
      return [];
    }

    if (!session.SetOf(faces[0]).IsPerson)
    {
      return AnimalFitOf(session, faces);
    }

    var embeddings = session.Faces.Embeddings;
    var sum = new float[D];
    foreach (var face in faces)
    {
      embeddings.AddUnit(sum, face);
    }

    session.Averages.Settle();
    var result = new FaceFit[faces.Count];
    Parallel.For(
            0,
            faces.Count,
            () => (Unit: new float[D], Others: new float[D]),
            (i, _, buffers) =>
            {
              var face = faces[i];
              embeddings.CopyUnit(face, buffers.Unit);
              var own = 1f;
              if (faces.Count > 1)
              {
                TensorPrimitives.Subtract(sum, buffers.Unit, buffers.Others);
                var length = TensorPrimitives.Norm(buffers.Others);
                own = TensorPrimitives.Dot(buffers.Unit, buffers.Others) / (length > 0 ? length : 1f);
              }

              var other = -1;
              var otherLikeness = 0f;
              if (own < SureLikeness)
              {
                var best = session.Averages.Likeness(buffers.Unit, skipPerson: person);
                if (best.Person >= 0 && best.Likeness > own)
                {
                  other = best.Person;
                  otherLikeness = best.Likeness;
                }
              }

              result[i] = new FaceFit(face, own, other, otherLikeness, BandOf(session.OwnerSource[face], own, other >= 0));
              return buffers;
            },
            _ => { });

    return result;
  }

  /// <summary>
  /// The fit of each face a pet owns: its likeness is its score against the pet's other faces (the mean of the three
  /// most alike of them in other minnex items and of the face's own set, as a pet's score was measured; a face alone in
  /// its set scores 1, as an only face does), and it looks more like another pet when that pet scores higher by its
  /// nearest faces. The bands follow the thresholds of each face's set.
  /// </summary>
  private static IReadOnlyList<FaceFit> AnimalFitOf(FaceLearningSession session, IReadOnlyList<int> faces)
  {
    var embeddings = session.Faces.Embeddings;
    var items = session.Faces.Item;
    var result = new FaceFit[faces.Count];
    Parallel.For(0, faces.Count, i =>
    {
      var face = faces[i];
      Span<float> top = [-2f, -2f, -2f];
      for (var j = 0; j < faces.Count; j++)
      {
        var other = faces[j];
        if (other == face || items[other] == items[face] || session.Faces.SetOf(other) != session.Faces.SetOf(face))
        {
          continue;
        }

        var value = embeddings.Cosine(face, other);
        if (value > top[2])
        {
          top[2] = value;
          if (top[2] > top[1])
          {
            (top[1], top[2]) = (top[2], top[1]);
          }

          if (top[1] > top[0])
          {
            (top[0], top[1]) = (top[1], top[0]);
          }
        }
      }

      var sum = 0f;
      var taken = 0;
      foreach (var value in top)
      {
        if (value > -2f)
        {
          sum += value;
          taken++;
        }
      }

      var own = taken == 0 ? 1f : sum / taken;
      var scores = session.PersonScores(face);
      var (otherPet, otherLikeness) = scores.Best >= 0 && scores.BestScore > own ? (scores.Best, scores.BestScore) : (-1, 0f);
      result[i] = new FaceFit(face, own, otherPet, otherLikeness, BandOf(session.SetOf(face), session.OwnerSource[face], own, otherPet >= 0));
    });

    return result;
  }

  /// <summary>The band of a face by the thresholds of its learning set.</summary>
  public static FaceFitBand BandOf(FaceLearningSet set, FaceOwnerSource source, float likeness, bool looksMoreLikeSomeoneElse)
  {
    ArgumentNullException.ThrowIfNull(set);
    if (source == FaceOwnerSource.User)
    {
      return FaceFitBand.Sure;
    }

    if (likeness < set.LookAgainBelow || looksMoreLikeSomeoneElse)
    {
      return FaceFitBand.LookAgain;
    }

    if (source == FaceOwnerSource.Automatic)
    {
      return FaceFitBand.NamedForYou;
    }

    return likeness < set.SureFrom ? FaceFitBand.Probably : FaceFitBand.Sure;
  }

  public static FaceFitBand BandOf(FaceOwnerSource source, float likeness, bool looksMoreLikeSomeoneElse)
  {
    if (source == FaceOwnerSource.User)
    {
      return FaceFitBand.Sure;
    }

    if (likeness < LookAgainBelow || looksMoreLikeSomeoneElse)
    {
      return FaceFitBand.LookAgain;
    }

    if (source == FaceOwnerSource.Automatic)
    {
      return FaceFitBand.NamedForYou;
    }

    return likeness < SureLikeness ? FaceFitBand.Probably : FaceFitBand.Sure;
  }

  /// <summary>
  /// The groups that are clearly one named person: the group's normalised mean face at 0.45 or more to the
  /// person's average face, and 0.08 over anyone else's. A group of an animal set is clearly one pet when the mean of
  /// its faces' scores for the pet reaches the set's <see cref="FaceLearningSet.NameFrom"/> and leads the second pet by
  /// <see cref="FaceLearningSet.NameMargin"/>.
  /// </summary>
  public static IReadOnlyList<GroupOwner> GroupOwners(FaceLearningSession session, IEnumerable<UnknownFaceGroup> groups)
  {
    session.Averages.Settle();
    var result = new List<GroupOwner>();
    var mean = new float[D];
    foreach (var group in groups)
    {
      if (group.Faces.Length > 0 && session.SetOf(group.Faces[0]) is { IsPerson: false } animals)
      {
        if (AnimalGroupOwner(session, animals, group) is { } owner)
        {
          result.Add(owner);
        }

        continue;
      }

      Array.Clear(mean);
      foreach (var face in group.Faces)
      {
        session.Faces.Embeddings.AddUnit(mean, face);
      }

      FaceEmbeddingMatrix.Normalize(mean);
      var best = session.Averages.Likeness(mean);
      if (best.Person >= 0 && best.Likeness >= GroupOwnerLikeness && best.Margin >= GroupOwnerMargin)
      {
        result.Add(new GroupOwner(group.Key, best.Person, best.Likeness, best.Margin));
      }
    }

    return result;
  }

  /// <summary>
  /// The faces that may be a person ("Is this Anna?", the suggestion bar): the faces suggested one by one as them,
  /// strongest first, then the faces of every unknown group that is clearly them, in the group's review order;
  /// without duplicates, without faces that already have an owner, without faces the user said are not them, and
  /// without faces in minnex items where the person already has a face. A face in a minnex item the files tag the person
  /// in, without saying which face is theirs, may well be them, and is offered.
  /// </summary>
  /// <remarks>Group owners are worked out once per regrouping; pass them in to answer for many persons.</remarks>
  public static IReadOnlyList<int> SuggestedFacesFor(
          FaceLearningSession session,
          int person,
          IReadOnlyList<UnknownGroupListing>? listings = null,
          IReadOnlyList<GroupOwner>? groupOwners = null)
  {
    session.Averages.Settle();
    var one = new List<int>();
    for (var face = 0; face < session.SuggestionPerson.Length; face++)
    {
      if (session.SuggestionPerson[face] == person)
      {
        one.Add(face);
      }
    }

    var unit = new float[D];
    var confidences = new Dictionary<int, float>(one.Count);
    foreach (var face in one)
    {
      confidences[face] = session.SuggestionConfidence(face, person, unit);
    }

    one.Sort((a, b) =>
    {
      var order = confidences[b].CompareTo(confidences[a]);
      if (order != 0)
      {
        return order;
      }

      var scoreOrder = session.SuggestionScore[b].CompareTo(session.SuggestionScore[a]);
      return scoreOrder != 0 ? scoreOrder : a.CompareTo(b);
    });
    listings ??= UnknownGroupListing.List(session);
    var owned = (groupOwners ?? GroupOwners(session, listings.Select(listing => listing.Group)))
            .Where(owner => owner.Person == person)
            .Select(owner => owner.GroupKey)
            .ToHashSet();
    var seen = new HashSet<int>();
    var result = new List<int>();
    foreach (var face in one)
    {
      // A face that already has an owner (named by the user, the file or automatically), or is a copy of one found in
      // another file of the photo, is never offered as someone else.
      if (seen.Add(face) && session.Owner[face] < 0 && !session.IsCopyOfOwnedFace(face) && !session.Intents.IsRejected(face, person)
          && !session.IsFaced(session.Faces.Item[face], person))
      {
        result.Add(face);
      }
    }

    foreach (var face in listings.Where(listing => owned.Contains(listing.Group.Key)).SelectMany(listing => listing.ReviewOrder))
    {
      if (seen.Add(face) && session.Owner[face] < 0 && !session.IsCopyOfOwnedFace(face) && !session.Intents.IsRejected(face, person)
          && !session.IsFaced(session.Faces.Item[face], person)
          && session.PassesGroupSuggestionGate(face, person))
      {
        result.Add(face);
      }
    }

    return result;
  }

  /// <summary>The pet an animal group is clearly of, by the mean of its faces' scores, or null.</summary>
  private static GroupOwner? AnimalGroupOwner(FaceLearningSession session, FaceLearningSet set, UnknownFaceGroup group)
  {
    var sums = new Dictionary<int, float>();
    foreach (var face in group.Faces)
    {
      var scores = session.PersonScores(face);
      if (scores.Best >= 0)
      {
        sums[scores.Best] = sums.GetValueOrDefault(scores.Best) + scores.BestScore;
      }

      if (scores.Second >= 0)
      {
        sums[scores.Second] = sums.GetValueOrDefault(scores.Second) + scores.SecondScore;
      }
    }

    var ranked = sums.Select(pair => (Person: pair.Key, Mean: pair.Value / group.Faces.Length)).OrderByDescending(entry => entry.Mean).ThenBy(entry => entry.Person).ToList();
    if (ranked.Count == 0)
    {
      return null;
    }

    var margin = ranked.Count > 1 ? ranked[0].Mean - ranked[1].Mean : ranked[0].Mean;
    return ranked[0].Mean >= set.NameFrom && margin >= set.NameMargin ? new GroupOwner(group.Key, ranked[0].Person, ranked[0].Mean, margin) : null;
  }

  /// <summary>
  /// How alike faces are to a selection ("select alike"): the mean similarity to the selected faces, never for a face
  /// in the same minnex item as a selected face, nor for a face of another learning set than the first selected face.
  /// </summary>
  public static IReadOnlyDictionary<int, float> LikenessToSelection(FaceLearningSession session, IReadOnlyCollection<int> selected, IEnumerable<int> faces)
  {
    var result = new Dictionary<int, float>();
    if (selected.Count == 0)
    {
      return result;
    }

    var set = session.Faces.SetOf(selected.First());
    selected = selected.Where(face => session.Faces.SetOf(face) == set).ToArray();
    var items = selected.Select(face => session.Faces.Item[face]).ToHashSet();
    var picked = selected.ToHashSet();
    var among = faces.Where(face => !picked.Contains(face) && !items.Contains(session.Faces.Item[face]) && session.Faces.SetOf(face) == set).Distinct().ToArray();

    // The mean cosine to the selected faces is the cosine with the sum of their unit vectors, over how many there
    // are: one pass over the selection and one over the faces, however many of each.
    var embeddings = session.Faces.Embeddings;
    var sum = new float[D];
    foreach (var face in selected)
    {
      embeddings.AddUnit(sum, face);
    }

    var values = new float[among.Length];
    Parallel.For(0, among.Length, () => new float[D], (i, _, unit) =>
    {
      embeddings.CopyUnit(among[i], unit);
      values[i] = TensorPrimitives.Dot(unit, sum) / selected.Count;
      return unit;
    }, _ => { });
    for (var i = 0; i < among.Length; i++)
    {
      result[among[i]] = values[i];
    }

    return result;
  }
}
