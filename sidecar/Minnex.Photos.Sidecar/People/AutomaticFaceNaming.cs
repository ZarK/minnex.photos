using System.Collections.Concurrent;
using System.Numerics.Tensors;

namespace Minnex.Photos.Sidecar.People;

/// <summary>
/// Names faces without asking, only when every sign agrees. The thresholds were measured for the AuraFace glintr100
/// embedding (6,000 named faces taken as new, and again with their own person left out: no face named wrongly, no
/// stranger named); they must be measured again before another embedding model is used.
/// </summary>
public static class AutomaticFaceNaming
{
  public const int MinimumReferenceFaces = 20;
  public const int MinimumPx = 40;
  public const float NearestMean = 0.5f;
  public const float GroupLikeness = 0.5f;
  public const float NeighbourLikeness = 0.6f;
  public const float NeighbourMargin = 0.15f;
  public const float DirectLikeness = 0.65f;
  public const float DirectMargin = 0.2f;
  public const float DirectClosest = 0.6f;
  public const int DirectSampleSize = 300;
  public const float SampleSharpnessCap = 400f;
  public const double AgeVetoMinYears = 18.0;
  public const double AgeVetoMinZ = 4.0;
  private const int D = FaceEmbeddingMatrix.Dimensions;

  /// <summary>
  /// One pass over the free faces. Which faces: detected faces of 40 px or more with no owner, no answer of any kind,
  /// no automatic name yet and no look-alike set-aside. Each gets one candidate person, from the first source that
  /// applies: its nearest reference faces (per person the nearest three, the highest mean at 0.5 or more), else its
  /// suggestion, else, in an unknown group, the person whose average face is most like the group's mean face (0.5 or
  /// more); the person must be able (active, 20 or more reference faces). Rule a: the candidate came from the nearest
  /// reference faces, is the person the face is most like, at 0.6 or more and 0.15 over the next person. Rule b: the
  /// person the face is most like is the candidate, at 0.65 or more and 0.2 over the next, and the face's three
  /// closest among the person's best 300 reference faces (other minnex items) average 0.6 or more. Never a person
  /// rejected for the face, a person who already has a face or face region in the minnex item, a capture time
  /// outside the person's life (photos of screens and prints excepted), or a second face of one person in one minnex
  /// item within the pass (the most alike face keeps the name).
  /// A face of an animal set is named by the rule its species was measured with (the matched rule of the pets on
  /// main): its best pet by the mean of the three most alike reference faces among its nearest faces scores the set's
  /// <see cref="FaceLearningSet.NameFrom"/> or more and leads the second pet by <see cref="FaceLearningSet.NameMargin"/>,
  /// and the pet has <see cref="FaceLearningSet.NameReferences"/> reference faces; the same "never" rules apply.
  /// </summary>
  public static Dictionary<int, AutomaticFaceName> Run(FaceLearningSession session, int pass)
  {
    var faces = session.Faces;
    var averages = session.Averages;
    averages.Settle();
    var persons = session.Persons;
    bool Able(int person) =>
            person >= 0 && person < persons.Count && persons[person].Fits(FaceSetKind.Person) && averages.ReferenceCount(person) >= MinimumReferenceFaces;

    var candidates = new (int Person, bool Near)[faces.Count];
    Array.Fill(candidates, (-1, false));
    var animals = new ConcurrentBag<(int Face, AutomaticFaceName Name)>();
    Parallel.For(0, faces.Count, face =>
    {
      if (!IsOpen(session, face))
      {
        return;
      }

      if (faces.SetOf(face) != FaceSetKind.Person)
      {
        if (AnimalName(session, face, pass) is { } name)
        {
          animals.Add((face, name));
        }

        return;
      }

      var (person, mean) = NearestReferences(session, face);
      if (person >= 0 && mean >= NearestMean && Able(person))
      {
        candidates[face] = (person, true);
      }
      else if (Able(session.SuggestionPerson[face]))
      {
        candidates[face] = (session.SuggestionPerson[face], false);
      }
    });

    var mean = new float[D];
    foreach (var group in session.Groups)
    {
      if (group.Faces.Length == 0 || faces.SetOf(group.Faces[0]) != FaceSetKind.Person)
      {
        continue;
      }

      Array.Clear(mean);
      foreach (var face in group.Faces)
      {
        faces.Embeddings.AddUnit(mean, face);
      }

      FaceEmbeddingMatrix.Normalize(mean);
      var likeness = averages.Likeness(mean);
      if (likeness.Person < 0 || likeness.Likeness < GroupLikeness || !Able(likeness.Person))
      {
        continue;
      }

      foreach (var face in group.Faces)
      {
        if (IsOpen(session, face) && candidates[face].Person < 0)
        {
          candidates[face] = (likeness.Person, false);
        }
      }
    }

    var samples = new ConcurrentDictionary<int, ReferenceSample>();
    var accepted = new ConcurrentBag<(int Face, AutomaticFaceName Name)>();
    Parallel.For(
            0,
            faces.Count,
            () => new float[D],
            (face, _, unit) =>
            {
              var (person, near) = candidates[face];
              if (person < 0)
              {
                return unit;
              }

              faces.Embeddings.CopyUnit(face, unit);
              var likeness = averages.Likeness(unit);
              if (likeness.Person != person)
              {
                return unit;
              }

              AutomaticNamingRule rule;
              if (near && likeness.Likeness >= NeighbourLikeness && likeness.Margin >= NeighbourMargin)
              {
                rule = AutomaticNamingRule.ByNeighbours;
              }
              else if (likeness.Likeness >= DirectLikeness
                      && likeness.Margin >= DirectMargin
                      && samples.GetOrAdd(person, p => ReferenceSample.Build(session, p)).ClosestThreeMean(unit, faces.Item[face]) >= DirectClosest)
              {
                rule = AutomaticNamingRule.Direct;
              }
              else
              {
                return unit;
              }

              var item = faces.Item[face];
              var context = session.Items[item];
              if (session.Intents.IsRejected(face, person)
                      || session.IsFaced(item, person)
                      || !persons[person].CanAppearAt(context.CaptureTime, context.Surface)
                      || HasExtremeAgeContradiction(faces, context, persons[person], face))
              {
                return unit;
              }

              accepted.Add((face, new AutomaticFaceName(person, rule, likeness.Likeness, likeness.Margin, pass)));
              return unit;
            },
            _ => { });

    // One face per person per minnex item, also within this pass: the most alike face keeps the name.
    var best = new Dictionary<(int Item, int Person), (int Face, AutomaticFaceName Name)>();
    foreach (var entry in accepted.Concat(animals))
    {
      var key = (faces.Item[entry.Face], entry.Name.Person);
      if (!best.TryGetValue(key, out var held)
              || entry.Name.Likeness > held.Name.Likeness
              || (entry.Name.Likeness == held.Name.Likeness && entry.Face < held.Face))
      {
        best[key] = entry;
      }
    }

    return best.Values.ToDictionary(entry => entry.Face, entry => entry.Name);
  }

  /// <summary>
  /// Conservative automatic-naming veto: blocks ONLY extreme generational contradictions on reliably dated
  /// non-print/non-screen photos when the candidate has a known birth date and the face has a Tier 2 age reading.
  /// </summary>
  internal static bool HasExtremeAgeContradiction(FaceLearningFaces faces, FaceLearningItem context, LearningPerson person, int face)
  {
    if (context.Surface != CaptureSurface.None
        || !context.ReliableCaptureTime
        || context.CaptureTime is not { } captureTime
        || person.AgeAt(captureTime) is not { } trueAge
        || !faces.TryGetTier2Age(face, out var ageEst, out var ageSd))
    {
      return false;
    }

    var diff = Math.Abs(trueAge - ageEst);
    var z = diff / Math.Max(ageSd, 0.5);
    return diff >= AgeVetoMinYears && z >= AgeVetoMinZ;
  }

  /// <summary>The name an animal face gets by its set's rule, or null.</summary>
  private static AutomaticFaceName? AnimalName(FaceLearningSession session, int face, int pass)
  {
    var set = session.SetOf(face);
    var (person, score, _, second) = RankReferences(session, face);
    var margin = second < 0 ? score : score - second;
    if (person < 0 || score < set.NameFrom || margin < set.NameMargin
        || !session.Fits(person, face) || session.Averages.ReferenceCount(person) < set.NameReferences)
    {
      return null;
    }

    var item = session.Faces.Item[face];
    var context = session.Items[item];
    if (session.Intents.IsRejected(face, person) || session.IsFaced(item, person) || !session.Persons[person].CanAppearAt(context.CaptureTime, context.Surface))
    {
      return null;
    }

    return new AutomaticFaceName(person, AutomaticNamingRule.ByNeighbours, score, margin, pass);
  }

  /// <summary>
  /// The two persons whose reference faces among this face's nearest faces in other minnex items are most like it, by
  /// the mean of each person's first three (the nearest); −1 when absent.
  /// </summary>
  internal static (int Best, float BestMean, int Second, float SecondMean) RankReferences(FaceLearningSession session, int face)
  {
    var ids = session.Neighbours.Faces(face);
    var sims = session.Neighbours.Similarities(face);
    var item = session.Faces.Item[face];
    Span<int> who = stackalloc int[ids.Length];
    Span<float> sum = stackalloc float[ids.Length];
    Span<int> taken = stackalloc int[ids.Length];
    var count = 0;
    for (var j = 0; j < ids.Length; j++)
    {
      var other = ids[j];
      if (session.Faces.Item[other] == item || !session.IsReference(other) || !session.Fits(session.Owner[other], face))
      {
        continue;
      }

      var person = session.Owner[other];
      var slot = who[..count].IndexOf(person);
      if (slot < 0)
      {
        slot = count++;
        who[slot] = person;
        sum[slot] = 0;
        taken[slot] = 0;
      }

      if (taken[slot] < 3)
      {
        sum[slot] += sims[j];
        taken[slot]++;
      }
    }

    var best = -1;
    var bestMean = -1f;
    var secondPerson = -1;
    var secondMean = -1f;
    for (var slot = 0; slot < count; slot++)
    {
      var mean = sum[slot] / taken[slot];
      if (mean > bestMean)
      {
        (secondPerson, secondMean) = (best, bestMean);
        (best, bestMean) = (who[slot], mean);
      }
      else if (mean > secondMean)
      {
        (secondPerson, secondMean) = (who[slot], mean);
      }
    }

    return (best, bestMean, secondPerson, secondMean);
  }

  private static bool IsOpen(FaceLearningSession session, int face) =>
          (session.Faces.SetOf(face) == FaceSetKind.Person ? session.Faces.Px[face] >= MinimumPx : session.Faces.Px[face] > 0)
          && session.Owner[face] < 0
          && session.Intents.Answer[face] == FaceAnswer.NoAnswer
          && !session.AutomaticNames.ContainsKey(face)
          && !session.IsLookAlikeSetAside(face);

  // Per person, the mean of the first three (the nearest) of their reference faces among this face's nearest faces
  // in other minnex items; the person with the highest mean.
  private static (int Person, float Mean) NearestReferences(FaceLearningSession session, int face)
  {
    var ids = session.Neighbours.Faces(face);
    var sims = session.Neighbours.Similarities(face);
    var item = session.Faces.Item[face];
    Span<int> who = stackalloc int[ids.Length];
    Span<float> sum = stackalloc float[ids.Length];
    Span<int> taken = stackalloc int[ids.Length];
    var count = 0;
    for (var j = 0; j < ids.Length; j++)
    {
      var other = ids[j];
      if (session.Faces.Item[other] == item || !session.IsReference(other))
      {
        continue;
      }

      var person = session.Owner[other];
      var slot = who[..count].IndexOf(person);
      if (slot < 0)
      {
        slot = count++;
        who[slot] = person;
        sum[slot] = 0;
        taken[slot] = 0;
      }

      if (taken[slot] < 3)
      {
        sum[slot] += sims[j];
        taken[slot]++;
      }
    }

    var bestPerson = -1;
    var bestMean = 0f;
    for (var slot = 0; slot < count; slot++)
    {
      var mean = sum[slot] / taken[slot];
      if (mean > bestMean)
      {
        bestMean = mean;
        bestPerson = who[slot];
      }
    }

    return (bestPerson, bestMean);
  }

  // A person's best reference faces, ranked by px × min(sharpness, 400), as unit vectors for direct comparison.
  private sealed class ReferenceSample
  {
    private readonly float[] vectors;
    private readonly int[] items;

    private ReferenceSample(float[] vectors, int[] items)
    {
      this.vectors = vectors;
      this.items = items;
    }

    public static ReferenceSample Build(FaceLearningSession session, int person)
    {
      var faces = session.Faces;
      var refs = new List<int>();
      for (var face = 0; face < faces.Count; face++)
      {
        if (session.Owner[face] == person && session.IsReference(face))
        {
          refs.Add(face);
        }
      }

      var chosen = refs
              .OrderByDescending(face => faces.Px[face] * Math.Min(faces.Sharpness[face], SampleSharpnessCap))
              .ThenBy(face => face)
              .Take(DirectSampleSize)
              .ToArray();
      var vectors = new float[chosen.Length * D];
      for (var i = 0; i < chosen.Length; i++)
      {
        faces.Embeddings.CopyUnit(chosen[i], vectors.AsSpan(i * D, D));
      }

      return new ReferenceSample(vectors, [.. chosen.Select(face => faces.Item[face])]);
    }

    public float ClosestThreeMean(ReadOnlySpan<float> unit, int item)
    {
      Span<float> top = [-1f, -1f, -1f];
      for (var i = 0; i < items.Length; i++)
      {
        if (items[i] == item)
        {
          continue;
        }

        var value = TensorPrimitives.Dot(unit, vectors.AsSpan(i * D, D));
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
        if (value > -1f)
        {
          sum += value;
          taken++;
        }
      }

      return taken == 0 ? 0f : sum / taken;
    }
  }
}
