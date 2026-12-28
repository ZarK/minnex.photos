namespace Minnex.Photos.Sidecar.People;

public enum NameCandidateReasonKind : byte
{
  /// <summary>The minnex items are tagged with the person, without a face of theirs.</summary>
  Tagged,
  LooksAlike,

  /// <summary>Related to the person the sheet is about.</summary>
  Relation,

  /// <summary>Family of the user.</summary>
  YourFamily,

  /// <summary>In photos within a year of these.</summary>
  Around,

  /// <summary>The face's suggested person, put first in the per-photo sheet.</summary>
  Suggested,

  /// <summary>Already named on other faces of this collage; ItemCount carries how many.</summary>
  InCollage,

  /// <summary>
  /// Named by face in some of these photos too, so one of the two names may be wrong there: ItemCount carries in how
  /// many, TaggedCount how many photos there are.
  /// </summary>
  Together,
}

/// <summary>
/// One reason a person is offered. Tagged carries the tagged count and the number of minnex items; Relation and
/// YourFamily carry the kind (what the candidate is to the other person) and that other person.
/// </summary>
public readonly record struct NameCandidateReason(
        NameCandidateReasonKind Kind,
        int TaggedCount = 0,
        int ItemCount = 0,
        RelationshipKind? Relationship = null,
        int OtherPerson = -1);

public sealed record NameCandidate(int Person, float Score, float? Likeness, IReadOnlyList<NameCandidateReason> Reasons);

/// <summary>What a name field offers besides the faces: the sheet's subject, persons it leaves out, the user and links.</summary>
public sealed record NameCandidateContext(
        RelationshipGraph Relationships,
        PeopleTimeIndex TimeIndex,
        int Me = -1,
        int AboutPerson = -1,
        IReadOnlySet<int>? Excluded = null,
        bool LikenessAvailable = true);

/// <summary>
/// Who a set of faces could be. Likeness decides: the faces' combined average against each person's average face.
/// The candidates are of the faces' kind: persons for a person's faces, pets of every species or of none for an
/// animal's. A pet whose species is the detected species of the faces gets +0.3; another species, a species no set
/// learns or no species adds nothing and takes nothing away. Relations to the person the sheet is about (+0.02),
/// family of the user (+0.01) and being around at the time (+min(0.01, 0.001 × minnex items within 365 days, from 3))
/// only break near-ties; persons tagged on t of these n
/// minnex items without a face get +min(0.3, 0.6 × t / n). A person with no reference faces scores 0.2 (0.12 while
/// likeness is not available). Persons merged or removed, excluded by the sheet, not alive at any of the capture
/// times (screens, prints and collages excepted), or with their own face in one photo of a single face, are left out.
/// With their own face in more than 10% of several minnex items, a person who is already named in at least half of the
/// items (and at least two) is left out unless likeness is extraordinarily high (0.58 or more for persons, sure for
/// animals); otherwise a person who looks alike (0.40 or more) stays, lowered by min(0.25, 0.30 × share) and with the
/// reason "together" and the count, since a name in those photos may be wrong. One who does not look alike is left out.
/// In a collage one person can be on many faces: when every face is in one
/// collage, a person named on other faces of it is kept and gets +0.5, with the reason "in this collage" and the count.
/// A person is listed only with a reason or a likeness; the top 5 by score.
/// </summary>
public static class NameCandidates
{
  public const int MaximumCandidates = 5;
  public const float NoAverageScore = 0.2f;
  public const float NoLikenessScore = 0.12f;
  public const float LooksAlikeLikeness = 0.40f;
  public const float RelationBonus = 0.02f;
  public const float FamilyBonus = 0.01f;
  public const int AroundMinimum = 3;
  public const float AroundPerItem = 0.001f;
  public const float AroundCap = 0.01f;
  public const float TaggedShareWeight = 0.6f;
  public const float TaggedCap = 0.3f;
  public const double FacedShareLimit = 0.1;
  public const double TogetherMajorityShare = 0.5;
  public const float TogetherMajorityLikeness = 0.58f;
  public const float InCollageBonus = 0.5f;
  public const float TogetherWeight = 0.30f;
  public const float TogetherCap = 0.25f;
  public const float SpeciesBonus = 0.3f;
  public const float AgeMatchBonus = 0.03f;
  public const float AgeMismatchPenalty = 0.08f;
  public const double AgeMatchMaxZ = 1.5;
  public const double AgeMismatchMinZ = 3.5;
  public const double AgeMismatchMinYears = 12.0;
  public static readonly TimeSpan AroundWindow = TimeSpan.FromDays(365);
  private const int D = FaceEmbeddingMatrix.Dimensions;

  public static IReadOnlyList<NameCandidate> For(FaceLearningSession session, IReadOnlyCollection<int> faces, NameCandidateContext context)
  {
    if (faces.Count == 0)
    {
      return [];
    }

    // Only persons of the faces' kind are candidates: a pet of any species or of none for an animal's faces, a person
    // for a person's. A looks-alike reason for an animal's faces starts where the faces' set suggests from.
    var set = session.SetOf(faces.First());
    var looksAlike = set.IsPerson ? LooksAlikeLikeness : set.SuggestFrom;
    var majorityLooksAlike = set.IsPerson ? TogetherMajorityLikeness : Math.Max(looksAlike, set.SureFrom);
    var likeness = new Dictionary<int, float>();
    var averages = session.Averages;
    if (context.LikenessAvailable)
    {
      var mean = new float[D];
      foreach (var face in faces)
      {
        session.Faces.Embeddings.AddUnit(mean, face);
      }

      FaceEmbeddingMatrix.Normalize(mean);
      averages.Settle();
      for (var person = 0; person < averages.PersonCount; person++)
      {
        if (averages.HasAverage(person))
        {
          likeness[person] = System.Numerics.Tensors.TensorPrimitives.Dot(mean, averages.Average(person));
        }
      }
    }

    var items = faces.Select(face => session.Faces.Item[face]).Distinct().ToArray();
    var faced = new Dictionary<int, int>();
    var tagged = new Dictionary<int, int>();
    foreach (var item in items)
    {
      foreach (var presence in session.ItemPeople[item])
      {
        var counts = presence.Faced ? faced : tagged;
        counts[presence.Person] = counts.GetValueOrDefault(presence.Person) + 1;
      }
    }

    // Every face in one collage: the people already named on its other faces are who these faces most likely are.
    var inCollage = new Dictionary<int, int>();
    if (items.Length == 1 && session.Items[items[0]].Surface == CaptureSurface.Collage)
    {
      foreach (var other in session.ItemFaces.FacesOf(items[0]))
      {
        if (session.Owner[other] >= 0 && !faces.Contains(other))
        {
          inCollage[session.Owner[other]] = inCollage.GetValueOrDefault(session.Owner[other]) + 1;
        }
      }
    }

    var times = items
            .Select(item => session.Items[item].CaptureTime)
            .Where(time => time.HasValue)
            .Select(time => time!.Value)
            .ToArray();
    var around = context.TimeIndex.CountAround(session, times, AroundWindow);
    var pool = new SortedSet<int>(likeness.Keys);
    pool.UnionWith(around.Keys);
    pool.UnionWith(tagged.Keys);
    pool.UnionWith(inCollage.Keys);
    foreach (var link in context.Relationships.Links)
    {
      pool.Add(link.A);
      pool.Add(link.B);
    }

    var result = new List<NameCandidate>();
    foreach (var person in pool)
    {
      if (person < 0 || person >= session.Persons.Count || !session.Persons[person].Fits(set.Kind)
              || (context.Excluded?.Contains(person) ?? false))
      {
        continue;
      }

      // Named by face in these photos: in one photo that is someone else; across several photos, already being named
      // on another face is strong evidence this face is a different person (e.g. a sibling). When already confirmed in
      // at least half of the photos (and at least two), exclude unless likeness is extraordinarily high; otherwise keep
      // only when looking alike, lowered strongly by co-occurrence share.
      var facedCount = faced.GetValueOrDefault(person);
      var together = facedCount > Math.Max(0, items.Length * FacedShareLimit) && !inCollage.ContainsKey(person);
      var majorityTogether = together && facedCount >= 2 && (double)facedCount / items.Length >= TogetherMajorityShare;
      var requiredLikeness = majorityTogether ? majorityLooksAlike : looksAlike;
      if (together && (items.Length == 1 || !(likeness.TryGetValue(person, out var strong) && strong >= requiredLikeness)))
      {
        continue;
      }

      var life = session.Persons[person];
      if (!items.All(item => life.CanAppearAt(session.Items[item].CaptureTime, session.Items[item].Surface)))
      {
        continue;
      }

      var reasons = new List<NameCandidateReason>();
      float? alike = likeness.TryGetValue(person, out var value) ? value : null;
      var score = alike ?? (context.LikenessAvailable ? NoAverageScore : NoLikenessScore);
      if (session.Persons[person].SameSpecies(set.Kind))
      {
        score += SpeciesBonus;
      }

      if (alike >= looksAlike)
      {
        reasons.Add(new NameCandidateReason(NameCandidateReasonKind.LooksAlike));
      }

      var relation = context.AboutPerson >= 0 && context.AboutPerson != person
              ? context.Relationships.RelationTo(person, context.AboutPerson)
              : null;
      if (relation is { } kind)
      {
        score += RelationBonus;
        reasons.Add(new NameCandidateReason(NameCandidateReasonKind.Relation, Relationship: kind, OtherPerson: context.AboutPerson));
      }

      var toMe = context.Me >= 0 && person != context.Me ? context.Relationships.RelationTo(person, context.Me) : null;
      if (toMe is { } mine && RelationshipKinds.IsFamily(mine))
      {
        score += FamilyBonus;
        if (relation is null)
        {
          reasons.Add(new NameCandidateReason(NameCandidateReasonKind.YourFamily, Relationship: mine, OtherPerson: context.Me));
        }
      }

      var aroundCount = around.GetValueOrDefault(person);
      if (aroundCount >= AroundMinimum)
      {
        score += Math.Min(AroundCap, aroundCount * AroundPerItem);
        reasons.Add(new NameCandidateReason(NameCandidateReasonKind.Around));
      }

      var taggedCount = tagged.GetValueOrDefault(person);
      if (taggedCount > 0)
      {
        score += Math.Min(TaggedCap, TaggedShareWeight * taggedCount / items.Length);
        reasons.Insert(0, new NameCandidateReason(NameCandidateReasonKind.Tagged, taggedCount, items.Length));
      }

      if (inCollage.TryGetValue(person, out var already))
      {
        score += InCollageBonus;
        reasons.Insert(0, new NameCandidateReason(NameCandidateReasonKind.InCollage, ItemCount: already));
      }

      if (together)
      {
        score -= Math.Min(TogetherCap, TogetherWeight * facedCount / items.Length);
        reasons.Add(new NameCandidateReason(NameCandidateReasonKind.Together, TaggedCount: items.Length, ItemCount: facedCount));
      }

      // Soft Tier 2 age tie-breaker on dated non-print/non-screen photos when candidate has a birth date; never hard-excludes.
      if (set.IsPerson && life.Born is not null)
      {
        score += ComputeTier2AgeTieBreaker(session, faces, life);
      }

      if (reasons.Count > 0 || alike.HasValue)
      {
        result.Add(new NameCandidate(person, score, alike, reasons));
      }
    }

    return [.. result.OrderByDescending(candidate => candidate.Score).ThenBy(candidate => candidate.Person).Take(MaximumCandidates)];
  }

  private static float ComputeTier2AgeTieBreaker(FaceLearningSession session, IReadOnlyCollection<int> faces, LearningPerson life)
  {
    var sumDelta = 0f;
    var eligible = 0;
    foreach (var face in faces)
    {
      if (!session.Faces.TryGetTier2Age(face, out var ageEst, out var ageSd))
      {
        continue;
      }

      var item = session.Items[session.Faces.Item[face]];
      if (item.Surface != CaptureSurface.None || !item.ReliableCaptureTime || item.CaptureTime is not { } captureTime)
      {
        continue;
      }

      if (life.AgeAt(captureTime) is not { } trueAge)
      {
        continue;
      }

      var diff = Math.Abs(trueAge - ageEst);
      var z = diff / Math.Max(ageSd, 0.5);
      if (z <= AgeMatchMaxZ)
      {
        sumDelta += AgeMatchBonus;
      }
      else if (z >= AgeMismatchMinZ && diff >= AgeMismatchMinYears)
      {
        sumDelta -= AgeMismatchPenalty;
      }

      eligible++;
    }

    return eligible > 0 ? sumDelta / eligible : 0f;
  }

  /// <summary>
  /// The candidates for one face in the per-photo sheet: as for a set, and the face's suggested person first with
  /// the reason "looks like them", when that person is not in the photo already (in a collage they may be), not already
  /// listed and not left out.
  /// </summary>
  public static IReadOnlyList<NameCandidate> ForPhotoFace(FaceLearningSession session, int face, NameCandidateContext context)
  {
    var list = For(session, [face], context);
    var suggested = session.SuggestionPerson[face];
    var item = session.Faces.Item[face];
    if (suggested < 0 || (session.IsPresent(item, suggested) && session.Items[item].Surface != CaptureSurface.Collage) || list.Any(candidate => candidate.Person == suggested)
            || (context.Excluded?.Contains(suggested) ?? false))
    {
      return list;
    }

    return [new NameCandidate(suggested, session.SuggestionScore[face], null, [new NameCandidateReason(NameCandidateReasonKind.Suggested)]), .. list];
  }
}

/// <summary>
/// The dated minnex items in capture-time order, for "around at the time": which persons are in minnex items taken
/// near given times. People per minnex item are read from the session, so answers show at once.
/// </summary>
public sealed class PeopleTimeIndex
{
  private const int ParallelSlice = 32_768;
  private readonly long[] ticks;
  private readonly int[] items;

  public PeopleTimeIndex(IReadOnlyList<FaceLearningItem> source)
  {
    var dated = new List<(long Ticks, int Item)>();
    for (var item = 0; item < source.Count; item++)
    {
      if (source[item].CaptureTime is { } time)
      {
        dated.Add((time.Ticks, item));
      }
    }

    dated.Sort();
    ticks = [.. dated.Select(entry => entry.Ticks)];
    items = [.. dated.Select(entry => entry.Item)];
  }

  /// <summary>Per person, the number of minnex items taken less than the window before or after any of the times.</summary>
  public Dictionary<int, int> CountAround(FaceLearningSession session, IReadOnlyList<DateTime> times, TimeSpan window)
  {
    var result = new Dictionary<int, int>();
    if (times.Count == 0)
    {
      return result;
    }

    // Merge windows that overlap, so each minnex item counts once; then count the persons in the dated minnex items
    // inside them, in parallel slices when there are many.
    var sorted = times.Select(time => time.Ticks).Order().ToArray();
    var reach = window.Ticks;
    var ranges = new List<(int From, int To)>();
    var start = 0;
    while (start < sorted.Length)
    {
      var low = sorted[start] - reach;
      var high = sorted[start] + reach;
      var end = start + 1;
      while (end < sorted.Length && sorted[end] - reach < high)
      {
        high = sorted[end] + reach;
        end++;
      }

      var first = LowerBound(low + 1);
      var last = LowerBound(high);
      if (last > first)
      {
        ranges.Add((first, last));
      }

      start = end;
    }

    var slices = new List<(int From, int To)>();
    foreach (var (from, to) in ranges)
    {
      for (var at = from; at < to; at += ParallelSlice)
      {
        slices.Add((at, Math.Min(to, at + ParallelSlice)));
      }
    }

    if (slices.Count <= 1)
    {
      foreach (var (from, to) in slices)
      {
        Count(session, from, to, result);
      }

      return result;
    }

    var gate = new object();
    Parallel.ForEach(
            slices,
            () => new Dictionary<int, int>(),
            (slice, _, local) =>
            {
              Count(session, slice.From, slice.To, local);
              return local;
            },
            local =>
            {
              lock (gate)
              {
                foreach (var (person, count) in local)
                {
                  result[person] = result.GetValueOrDefault(person) + count;
                }
              }
            });
    return result;
  }

  private void Count(FaceLearningSession session, int from, int to, Dictionary<int, int> counts)
  {
    for (var i = from; i < to; i++)
    {
      foreach (var presence in session.ItemPeople[items[i]])
      {
        counts[presence.Person] = counts.GetValueOrDefault(presence.Person) + 1;
      }
    }
  }

  private int LowerBound(long value)
  {
    var lo = 0;
    var hi = ticks.Length;
    while (lo < hi)
    {
      var mid = (lo + hi) >>> 1;
      if (ticks[mid] < value)
      {
        lo = mid + 1;
      }
      else
      {
        hi = mid;
      }
    }

    return lo;
  }
}
