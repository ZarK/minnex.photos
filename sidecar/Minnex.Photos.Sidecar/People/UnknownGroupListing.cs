namespace Minnex.Photos.Sidecar.People;

/// <summary>
/// One unknown group as the "Who is this?" section and sheet show it: its free faces in review order (one face
/// per day first, the best of each day, then the rest of each day), how many lead, on how many days and in which
/// years it was photographed, who it is often with, who is tagged on its photos, and its likely person.
/// </summary>
public sealed class UnknownGroupListing
{
  public const int RecurringMinimumDays = 2;
  public const int MaximumOftenWith = 3;
  public const int MaximumTagged = 3;
  public const int MinimumVotes = 2;
  public const double VoteShare = 0.4;
  public const double TaggedShare = 0.5;

  private UnknownGroupListing(
          UnknownFaceGroup group,
          int[] reviewOrder,
          bool[] weakInOrder,
          int leadCount,
          int items,
          int days,
          int? firstYear,
          int? lastYear,
          int[] oftenWith,
          (int Person, int Count)[] tagged,
          int likelyPerson)
  {
    Group = group;
    ReviewOrder = reviewOrder;
    WeakInOrder = weakInOrder;
    LeadCount = leadCount;
    Items = items;
    Days = days;
    FirstYear = firstYear;
    LastYear = lastYear;
    OftenWith = oftenWith;
    Tagged = tagged;
    LikelyPerson = likelyPerson;
  }

  /// <summary>The group with only its faces that are still free.</summary>
  public UnknownFaceGroup Group { get; }

  public int[] ReviewOrder { get; }

  /// <summary>By place in <see cref="ReviewOrder"/>: the face joined the group after it formed.</summary>
  public bool[] WeakInOrder { get; }

  public int LeadCount { get; }

  public int Items { get; }

  /// <summary>Distinct capture days; a minnex item without a date counts as its own day.</summary>
  public int Days { get; }

  public bool Recurring => Days >= RecurringMinimumDays;

  public int? FirstYear { get; }

  public int? LastYear { get; }

  /// <summary>Up to 3 persons with their own face in these minnex items, most minnex items first.</summary>
  public int[] OftenWith { get; }

  /// <summary>Up to 3 persons tagged on these minnex items without a face in them, with their counts.</summary>
  public (int Person, int Count)[] Tagged { get; }

  /// <summary>The likely person, or −1.</summary>
  public int LikelyPerson { get; }

  /// <summary>Every group with at least 2 free faces, most faces first.</summary>
  public static IReadOnlyList<UnknownGroupListing> List(FaceLearningSession session)
  {
    var result = new List<UnknownGroupListing>();
    foreach (var group in session.Groups)
    {
      var free = group.Keep(session.IsFree);
      if (free is not null)
      {
        result.Add(Describe(session, free));
      }
    }

    return [.. result.OrderByDescending(listing => listing.Group.Faces.Length).ThenBy(listing => listing.Group.Key)];
  }

  /// <summary>The "Who is this?" order: recurring groups by days, then faces; then groups seen on one day, by faces.</summary>
  public static IReadOnlyList<UnknownGroupListing> WhoIsThisOrder(IEnumerable<UnknownGroupListing> listings) =>
          [.. listings
                  .OrderByDescending(listing => listing.Recurring)
                  .ThenByDescending(listing => listing.Recurring ? listing.Days : 0)
                  .ThenByDescending(listing => listing.Group.Faces.Length)
                  .ThenBy(listing => listing.Group.Key)];

  public static UnknownGroupListing Describe(FaceLearningSession session, UnknownFaceGroup group)
  {
    var faces = session.Faces;
    var set = session.SetOf(group.Key);
    var items = group.Faces.Select(face => faces.Item[face]).Distinct().ToArray();
    var faced = new Dictionary<int, int>();
    var tagged = new Dictionary<int, int>();
    foreach (var item in items)
    {
      foreach (var presence in session.ItemPeople[item])
      {
        if (presence.Faced)
        {
          faced[presence.Person] = faced.GetValueOrDefault(presence.Person) + 1;
        }
        else if (session.Persons[presence.Person].Fits(set.Kind))
        {
          tagged[presence.Person] = tagged.GetValueOrDefault(presence.Person) + 1;
        }
      }
    }

    // Each face's suggestion is never someone named by face in its own photo, so a person named in some of these
    // photos still gets the votes of the others.
    var votes = new Dictionary<int, int>();
    foreach (var face in group.Faces)
    {
      var person = session.SuggestionPerson[face];
      if (person >= 0 && session.Persons[person].Fits(set.Kind))
      {
        votes[person] = votes.GetValueOrDefault(person) + 1;
      }
    }

    var needed = Math.Max(MinimumVotes, group.Faces.Length * VoteShare);
    var (likely, count) = Top(votes);
    var unfacedTags = tagged.Where(entry => !faced.ContainsKey(entry.Key)).ToDictionary();
    var (taggedPerson, taggedCount) = Top(unfacedTags);
    if ((likely < 0 || count < needed) && taggedPerson >= 0 && taggedCount >= Math.Max(MinimumVotes, items.Length * TaggedShare))
    {
      likely = taggedPerson;
      count = int.MaxValue;
    }

    // One face per day first, the best of each, so one afternoon's burst does not fill the sheet; faces that formed
    // the group lead, faces that joined it later follow.
    var weak = new Dictionary<int, bool>(group.Faces.Length);
    for (var i = 0; i < group.Faces.Length; i++)
    {
      weak[group.Faces[i]] = group.Weak[i];
    }

    var ranked = group.Faces
            .OrderBy(face => weak[face] ? 1 : 0)
            .ThenByDescending(face => PersonPortraits.FaceIntrinsicQuality(faces, face))
            .ThenBy(face => face);
    var byDay = new List<List<int>>();
    var dayIndex = new Dictionary<long, int>();
    foreach (var face in ranked)
    {
      var item = faces.Item[face];
      // A dated minnex item is keyed by its day; an undated one is a day of its own.
      var key = session.Items[item].CaptureTime is { } time ? time.Date.Ticks : -1L - item;
      if (!dayIndex.TryGetValue(key, out var day))
      {
        day = byDay.Count;
        dayIndex[key] = day;
        byDay.Add([]);
      }

      byDay[day].Add(face);
    }

    var lead = byDay.Select(day => day[0]).OrderBy(face => weak[face] ? 1 : 0).ToArray();
    var order = lead.Concat(byDay.SelectMany(day => day.Skip(1))).ToArray();
    var years = items
            .Select(item => session.Items[item].CaptureTime)
            .Where(time => time.HasValue)
            .Select(time => time!.Value.Year)
            .ToArray();
    return new UnknownGroupListing(
            group,
            order,
            [.. order.Select(face => weak[face])],
            lead.Length,
            items.Length,
            byDay.Count,
            years.Length == 0 ? null : years.Min(),
            years.Length == 0 ? null : years.Max(),
            [.. faced.OrderByDescending(entry => entry.Value).ThenBy(entry => entry.Key).Take(MaximumOftenWith).Select(entry => entry.Key)],
            [.. unfacedTags.OrderByDescending(entry => entry.Value).ThenBy(entry => entry.Key).Take(MaximumTagged).Select(entry => (entry.Key, entry.Value))],
            likely >= 0 && count >= needed ? likely : -1);
  }

  /// <summary>
  /// Picks the best-quality visible face in <paramref name="group"/> for avatar/cover rendering (e.g. Social Circles),
  /// preferring strong core faces with frontal pose, sharpness, open eyes, and unclipped framing rather than <c>faces.Min()</c>.
  /// </summary>
  public static int BestCoverFace(FaceLearningSession session, UnknownFaceGroup group, Func<int, bool>? isVisible = null)
  {
    var faces = session.Faces;
    var bestFace = -1;
    var bestWeak = true;
    var bestQuality = float.NegativeInfinity;
    for (var i = 0; i < group.Faces.Length; i++)
    {
      var face = group.Faces[i];
      if (isVisible is not null && !isVisible(face))
      {
        continue;
      }

      var isWeak = group.Weak[i];
      var quality = PersonPortraits.FaceIntrinsicQuality(faces, face);
      if (bestFace < 0
          || (isWeak != bestWeak ? !isWeak
              : quality != bestQuality ? quality > bestQuality
              : face < bestFace))
      {
        bestFace = face;
        bestWeak = isWeak;
        bestQuality = quality;
      }
    }

    return bestFace >= 0 ? bestFace : group.Key;
  }

  private static (int Person, int Count) Top(Dictionary<int, int> counts)
  {
    var person = -1;
    var best = 0;
    foreach (var (key, value) in counts)
    {
      if (value > best || (value == best && person >= 0 && key < person))
      {
        person = key;
        best = value;
      }
    }

    return (person, best);
  }
}
