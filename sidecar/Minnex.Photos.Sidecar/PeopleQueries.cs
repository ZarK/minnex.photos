using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics.Tensors;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar.People;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// What the people surfaces read of one learning state, worked out once per version of it: the
/// unknown group listings in "Who is this?" order, the naming counts, per person the photo and face
/// counts, years and portrait, which minnex items are veiled, and the time index of name candidates.
/// Which groups are clearly a named person is worked out when a surface asks.
/// </summary>
/// <remarks>
/// A minnex item is veiled when it is out of sight (sensitive under the library's settings, or not
/// assessed yet) or shows a hidden person. A veiled photo feeds no people surface: no count, year,
/// portrait, face to review or evidence. Only a hidden person's own surfaces see the photos that are
/// veiled by them alone.
/// <para>
/// After answers, the views of the version before are carried over: a listing is described again
/// only when its group is new or holds a face the answers touched; everything else is counted again,
/// side by side where it is large.
/// </para>
/// </remarks>
internal sealed class PeopleViews
{
  private readonly FaceLearningSession session;

  // By the session's group object: its listing, or null when it has fewer than 2 free faces.
  private readonly Dictionary<UnknownFaceGroup, UnknownGroupListing?> listingOfGroup;

  // By face: the session's group object holding it.
  private readonly Dictionary<int, UnknownFaceGroup> groupOfFace;

  private readonly ConcurrentDictionary<int, GroupOwner?> ownerOfGroup;
  private readonly ConcurrentDictionary<int, IReadOnlyList<GroupOwner>> ownedByPerson;

  // By person: the face row of the portrait the user chose.
  private readonly Dictionary<int, int> chosenPortraits;

  // What is worked out once per version and does not depend on sight, shared by the views that sight moved.
  private readonly Memo versionMemo;

  // What is worked out once per version and sight, for the keys asked most recently.
  private readonly Memo sightMemo = new(MaximumRemembered);

  /// <summary>How many values, such as one person's faces, the views keep for the keys asked most recently.</summary>
  private const int MaximumRemembered = 32;

  /// <param name="generation">The learning state.</param>
  /// <param name="timeIndex">The time index of the state's minnex items.</param>
  /// <param name="previous">The views of an earlier version of the same learning state, to carry over.</param>
  /// <param name="changed">The faces changed since <paramref name="previous"/>; required with it.</param>
  /// <param name="outOfSight">The minnex item numbers that are out of sight, in ascending order.</param>
  /// <param name="sightStamp">The sight stamp <paramref name="outOfSight"/> was read at.</param>
  public PeopleViews(PeopleGeneration generation, PeopleTimeIndex timeIndex, PeopleViews? previous = null, IReadOnlySet<int>? changed = null, int[]? outOfSight = null, long sightStamp = 0, bool[]? hasThumbnail = null, long? thumbnailStamp = null)
  {
    session = generation.Session;
    Version = generation.Version;
    SightStamp = sightStamp;
    HasThumbnail = hasThumbnail ?? generation.HasThumbnail;
    ThumbnailStamp = thumbnailStamp ?? generation.ThumbnailStamp;
    ownerOfGroup = new();
    ownedByPerson = new();
    versionMemo = new(int.MaxValue);
    (listingOfGroup, groupOfFace, CarriedOver) = DescribeGroups(session, previous, changed);
    var listed = listingOfGroup.Values
        .OfType<UnknownGroupListing>()
        .OrderByDescending(listing => listing.Group.Faces.Length)
        .ThenBy(listing => listing.Group.Key)
        .ToList();
    Listings = UnknownGroupListing.WhoIsThisOrder(listed);
    ListingByKey = Listings.ToDictionary(listing => listing.Group.Key);
    Naming = NamingSummary.Count(session);
    var persons = generation.Persons.Count;
    PhotoCounts = new int[persons];
    FaceCounts = new int[persons];
    FirstYear = new int?[persons];
    LastYear = new int?[persons];
    Veiled = new bool[session.Items.Count];
    OutOfSightItems = outOfSight ?? Array.Empty<int>();
    OutOfSight = new bool[session.Items.Count];
    foreach (var item in OutOfSightItems)
    {
      if (item > 0 && item < OutOfSight.Length)
      {
        OutOfSight[item] = true;
      }
    }

    Hidden = new bool[persons];
    for (var person = 0; person < persons; person++)
    {
      // A hidden pet veils its photos as a hidden person does, as the Library veils them.
      Hidden[person] = generation.Person(person) is { Hidden: true, Exists: true } hidden && (hidden.Active || hidden.IsPet);
    }

    for (var item = 1; item < session.Items.Count; item++)
    {
      Veiled[item] = OutOfSight[item];
      foreach (var presence in session.ItemPeople[item])
      {
        Veiled[item] |= presence.Person < persons && Hidden[presence.Person];
      }
    }

    // A person counts only the photos the surfaces about them can show.
    for (var item = 1; item < session.Items.Count; item++)
    {
      var year = session.Items[item].CaptureTime?.Year;
      foreach (var presence in session.ItemPeople[item])
      {
        if (presence.Person >= persons || IsVeiledFor(session, item, presence.Person))
        {
          continue;
        }

        PhotoCounts[presence.Person]++;
        if (year is { } y)
        {
          FirstYear[presence.Person] = FirstYear[presence.Person] is { } first ? Math.Min(first, y) : y;
          LastYear[presence.Person] = LastYear[presence.Person] is { } last ? Math.Max(last, y) : y;
        }
      }
    }

    for (var row = 0; row < session.Owner.Length; row++)
    {
      var owner = session.Owner[row];
      if (owner >= 0 && owner < persons && !IsVeiledFor(session, session.Faces.Item[row], owner))
      {
        FaceCounts[owner]++;
      }
    }

    chosenPortraits = new Dictionary<int, int>();
    for (var person = 0; person < persons; person++)
    {
      if (generation.Person(person)?.PortraitFaceId is { } faceId && generation.RowOfFace.TryGetValue(faceId, out var row))
      {
        chosenPortraits[person] = row;
      }
    }

    Portraits = BuildPortraits(generation);
    TimeIndex = timeIndex;
    VisibleListings = FindVisibleListings();
  }

  /// <summary>
  /// The views of <paramref name="previous"/> with other minnex items out of sight: only the minnex items that came
  /// into or went out of sight are counted again, and portraits are chosen again only where they could change.
  /// Everything that does not depend on sight is shared with <paramref name="previous"/>.
  /// </summary>
  private PeopleViews(PeopleViews previous, PeopleGeneration generation, int[] outOfSight, long sightStamp)
  {
    session = previous.session;
    Version = previous.Version;
    SightStamp = sightStamp;
    HasThumbnail = previous.HasThumbnail;
    ThumbnailStamp = previous.ThumbnailStamp;
    listingOfGroup = previous.listingOfGroup;
    groupOfFace = previous.groupOfFace;
    ownerOfGroup = previous.ownerOfGroup;
    ownedByPerson = previous.ownedByPerson;
    chosenPortraits = previous.chosenPortraits;
    versionMemo = previous.versionMemo;
    CarriedOver = previous.Listings.Count;
    Listings = previous.Listings;
    ListingByKey = previous.ListingByKey;
    Naming = previous.Naming;
    TimeIndex = previous.TimeIndex;
    Hidden = previous.Hidden;
    OutOfSightItems = outOfSight;
    OutOfSight = (bool[])previous.OutOfSight.Clone();
    Veiled = (bool[])previous.Veiled.Clone();
    PhotoCounts = (int[])previous.PhotoCounts.Clone();
    FaceCounts = (int[])previous.FaceCounts.Clone();
    FirstYear = (int?[])previous.FirstYear.Clone();
    LastYear = (int?[])previous.LastYear.Clone();
    var persons = PhotoCounts.Length;
    var changedItems = Changed(previous.OutOfSightItems, outOfSight, OutOfSight.Length);
    foreach (var item in changedItems)
    {
      OutOfSight[item] = !OutOfSight[item];
      var veiled = OutOfSight[item];
      foreach (var presence in session.ItemPeople[item])
      {
        veiled |= presence.Person < persons && Hidden[presence.Person];
      }

      Veiled[item] = veiled;
    }

    // Counts and years move only for the persons in the minnex items that changed; a year that may have been a
    // person's first or last is found again over all their photos.
    var yearsAgain = new HashSet<int>();
    foreach (var item in changedItems)
    {
      var year = session.Items[item].CaptureTime?.Year;
      foreach (var presence in session.ItemPeople[item])
      {
        var person = presence.Person;
        if (person >= persons)
        {
          continue;
        }

        var before = previous.IsVeiledFor(session, item, person);
        var after = IsVeiledFor(session, item, person);
        if (before == after)
        {
          continue;
        }

        PhotoCounts[person] += after ? -1 : 1;
        if (year is not { } y)
        {
          continue;
        }

        if (after)
        {
          if (FirstYear[person] == y || LastYear[person] == y)
          {
            yearsAgain.Add(person);
          }
        }
        else
        {
          FirstYear[person] = FirstYear[person] is { } first ? Math.Min(first, y) : y;
          LastYear[person] = LastYear[person] is { } last ? Math.Max(last, y) : y;
        }
      }

      foreach (var face in session.ItemFaces.FacesOf(item))
      {
        var owner = session.Owner[face];
        if (owner >= 0 && owner < persons && previous.IsVeiledFor(session, item, owner) != IsVeiledFor(session, item, owner))
        {
          FaceCounts[owner] += IsVeiledFor(session, item, owner) ? -1 : 1;
        }
      }
    }

    if (yearsAgain.Count > 0)
    {
      foreach (var person in yearsAgain)
      {
        FirstYear[person] = null;
        LastYear[person] = null;
      }

      for (var item = 1; item < session.Items.Count; item++)
      {
        var year = session.Items[item].CaptureTime?.Year;
        if (year is not { } y)
        {
          continue;
        }

        foreach (var presence in session.ItemPeople[item])
        {
          if (yearsAgain.Contains(presence.Person) && !IsVeiledFor(session, item, presence.Person))
          {
            FirstYear[presence.Person] = FirstYear[presence.Person] is { } first ? Math.Min(first, y) : y;
            LastYear[presence.Person] = LastYear[presence.Person] is { } last ? Math.Max(last, y) : y;
          }
        }
      }
    }

    Portraits = MovePortraits(previous, generation, changedItems);
    VisibleListings = FindVisibleListings();
  }

  /// <summary>
  /// The views of <paramref name="previous"/> with updated thumbnail availability: counts and years stay as they
  /// were, portraits gain candidates whose thumbnails arrived, and visible groups follow.
  /// </summary>
  private PeopleViews(PeopleViews previous, PeopleGeneration generation, bool[] hasThumbnail, long thumbnailStamp)
  {
    session = previous.session;
    Version = previous.Version;
    SightStamp = previous.SightStamp;
    HasThumbnail = hasThumbnail;
    ThumbnailStamp = thumbnailStamp;
    listingOfGroup = previous.listingOfGroup;
    groupOfFace = previous.groupOfFace;
    ownerOfGroup = previous.ownerOfGroup;
    ownedByPerson = previous.ownedByPerson;
    chosenPortraits = previous.chosenPortraits;
    versionMemo = previous.versionMemo;
    CarriedOver = previous.Listings.Count;
    Listings = previous.Listings;
    ListingByKey = previous.ListingByKey;
    Naming = previous.Naming;
    TimeIndex = previous.TimeIndex;
    Hidden = previous.Hidden;
    OutOfSightItems = previous.OutOfSightItems;
    OutOfSight = previous.OutOfSight;
    Veiled = previous.Veiled;
    PhotoCounts = previous.PhotoCounts;
    FaceCounts = previous.FaceCounts;
    FirstYear = previous.FirstYear;
    LastYear = previous.LastYear;
    Portraits = MovePortraitsForThumbnails(previous, generation);
    VisibleListings = FindVisibleListings();
  }

  /// <summary>The views with the minnex items in <paramref name="outOfSight"/> out of sight, worked out from these.</summary>
  public PeopleViews WithOutOfSight(PeopleGeneration generation, int[] outOfSight, long sightStamp) =>
      ReferenceEquals(generation.Session, session) && generation.Version == Version
          ? new PeopleViews(this, generation, outOfSight, sightStamp)
          : throw new InvalidOperationException("Views follow the sight of their own learning state only.");

  /// <summary>The views with updated thumbnail availability, worked out from these.</summary>
  public PeopleViews WithThumbnails(PeopleGeneration generation, bool[] hasThumbnail, long thumbnailStamp) =>
      ReferenceEquals(generation.Session, session) && generation.Version == Version
          ? new PeopleViews(this, generation, hasThumbnail, thumbnailStamp)
          : throw new InvalidOperationException("Views follow the thumbnails of their own learning state only.");

  public long Version { get; }

  /// <summary>The sight stamp the minnex items out of sight were read at.</summary>
  public long SightStamp { get; }

  /// <summary>The <c>thumbnail_artifacts</c> stamp <see cref="HasThumbnail"/> reflects.</summary>
  public long ThumbnailStamp { get; }

  /// <summary>By minnex item number: whether the item's shown revision has a stored large or medium thumbnail.</summary>
  public bool[] HasThumbnail { get; }

  /// <summary>Whether <paramref name="item"/> already has a stored thumbnail that portraits and face review can show.</summary>
  public bool HasPicture(int item) => item > 0 && item < HasThumbnail.Length && HasThumbnail[item];

  /// <summary>How many groups kept the listing of the views carried over.</summary>
  public int CarriedOver { get; }

  public IReadOnlyList<UnknownGroupListing> Listings { get; }

  /// <summary>The listings with a face in a minnex item that is not veiled, in "Who is this?" order.</summary>
  public IReadOnlyList<UnknownGroupListing> VisibleListings { get; }

  public IReadOnlyDictionary<int, UnknownGroupListing> ListingByKey { get; }

  public NamingCounts Naming { get; }

  public int[] PhotoCounts { get; }

  public int[] FaceCounts { get; }

  public int?[] FirstYear { get; }

  public int?[] LastYear { get; }

  /// <summary>By minnex item number: out of sight, or a hidden person is in it.</summary>
  public bool[] Veiled { get; }

  /// <summary>By minnex item number: sensitive under the library's settings, or without an assessment and kept out as a flagged photo is.</summary>
  public bool[] OutOfSight { get; }

  /// <summary>The minnex item numbers that are out of sight, in ascending order, as the views were worked out with.</summary>
  public int[] OutOfSightItems { get; }

  /// <summary>By person number: the person is hidden.</summary>
  public bool[] Hidden { get; }

  public IReadOnlyDictionary<int, Portrait> Portraits { get; }

  public PeopleTimeIndex TimeIndex { get; }

  /// <summary>A value that depends on the learning state's version only, worked out once and kept with the views.</summary>
  public T RememberForVersion<T>(string key, Func<T> make) where T : class => versionMemo.Get(key, make);

  /// <summary>A value that depends on the version and on what is out of sight, worked out once for the keys asked most recently.</summary>
  public T Remember<T>(string key, Func<T> make) where T : class => sightMemo.Get(key, make);

  /// <summary>Values by key, the oldest let go of beyond a number; a value made twice side by side is kept once.</summary>
  private sealed class Memo
  {
    private readonly int maximum;
    private readonly Dictionary<string, object> values = new(StringComparer.Ordinal);
    private readonly Queue<string> order = new();

    public Memo(int maximum) => this.maximum = maximum;

    public T Get<T>(string key, Func<T> make) where T : class
    {
      lock (values)
      {
        if (values.TryGetValue(key, out var held))
        {
          return (T)held;
        }
      }

      var value = make();
      lock (values)
      {
        if (values.TryGetValue(key, out var raced))
        {
          return (T)raced;
        }

        values[key] = value;
        order.Enqueue(key);
        while (order.Count > maximum)
        {
          values.Remove(order.Dequeue());
        }
      }

      return value;
    }
  }

  /// <summary>The listing of the group that holds a face now, or null when the face is in no group of 2 or more free faces.</summary>
  public UnknownGroupListing? ListingOfFace(int face) =>
      groupOfFace.TryGetValue(face, out var group) && listingOfGroup.TryGetValue(group, out var listing) ? listing : null;

  /// <summary>The named person a listed group clearly is (<see cref="PersonFaceReview.GroupOwners"/>), or null.</summary>
  public GroupOwner? OwnerOf(UnknownGroupListing listing) =>
      ownerOfGroup.GetOrAdd(listing.Group.Key, _ =>
      {
        session.Averages.Settle();
        return PersonFaceReview.GroupOwners(session, [listing.Group]) is [var owner] ? owner : null;
      });

  /// <summary>
  /// The listed groups that are clearly <paramref name="person"/>, as <see cref="PersonFaceReview.GroupOwners"/>
  /// finds them: only groups whose mean face is as alike to the person's average face as an owner's must be are
  /// compared with everyone's.
  /// </summary>
  public IReadOnlyList<GroupOwner> OwnedBy(int person) =>
      ownedByPerson.GetOrAdd(person, _ =>
      {
        if (!session.Averages.HasAverage(person))
        {
          return Array.Empty<GroupOwner>();
        }

        session.Averages.Settle();
        var average = session.Averages.Average(person).ToArray();
        var candidates = new bool[Listings.Count];
        Parallel.For(0, Listings.Count, () => new float[FaceEmbeddingMatrix.Dimensions], (index, _, mean) =>
        {
          Array.Clear(mean);
          foreach (var face in Listings[index].Group.Faces)
          {
            session.Faces.Embeddings.AddUnit(mean, face);
          }

          FaceEmbeddingMatrix.Normalize(mean);
          candidates[index] = TensorPrimitives.Dot(mean, average) >= PersonFaceReview.GroupOwnerLikeness - 1e-4f;
          return mean;
        }, _ => { });
        return PersonFaceReview.GroupOwners(session, Listings.Where((_, index) => candidates[index]).Select(listing => listing.Group))
            .Where(owner => owner.Person == person)
            .ToList();
      });

  /// <summary>
  /// Whether a minnex item is veiled for a surface about <paramref name="person"/>: it is out of sight, or a hidden
  /// person other than them is in it.
  /// </summary>
  public bool IsVeiledFor(PeopleGeneration generation, int item, int person) => IsVeiledFor(generation.Session, item, person);

  private bool IsVeiledFor(FaceLearningSession session, int item, int person)
  {
    if (!Veiled[item])
    {
      return false;
    }

    if (OutOfSight[item])
    {
      return true;
    }

    foreach (var presence in session.ItemPeople[item])
    {
      if (presence.Person != person && presence.Person < Hidden.Length && Hidden[presence.Person])
      {
        return true;
      }
    }

    return false;
  }

  /// <summary>The minnex item numbers in one of two ascending lists and not in the other, between 1 and <paramref name="count"/>.</summary>
  private static List<int> Changed(int[] before, int[] after, int count)
  {
    var changed = new List<int>();
    int a = 0, b = 0;
    while (a < before.Length || b < after.Length)
    {
      int item;
      if (b >= after.Length || (a < before.Length && before[a] < after[b]))
      {
        item = before[a++];
      }
      else if (a >= before.Length || after[b] < before[a])
      {
        item = after[b++];
      }
      else
      {
        a++;
        b++;
        continue;
      }

      if (item > 0 && item < count && (changed.Count == 0 || changed[^1] != item))
      {
        changed.Add(item);
      }
    }

    return changed;
  }

  private IReadOnlyDictionary<int, Portrait> BuildPortraits(PeopleGeneration generation)
  {
    var veiled = Veiled;
    return PersonPortraits.Build(
        session,
        item => veiled[item] || !HasPicture(item),
        item => IsPortraitShaped(generation, item),
        chosenPortraits,
        face => PortraitFitBandOf(generation, face),
        face => PortraitHasConflictOf(generation, face));
  }

  internal static FaceFitBand? PortraitFitBandOf(PeopleGeneration generation, int face)
  {
    if ((uint)face >= (uint)generation.Fits.Length)
    {
      return null;
    }

    var owner = generation.Session.Owner[face];
    if (owner >= 0 && generation.FitOwner[face] == owner && generation.Fits[face] is { } stored)
    {
      return stored.Band;
    }

    return null;
  }

  internal static bool PortraitHasConflictOf(PeopleGeneration generation, int face)
  {
    if ((uint)face >= (uint)generation.Fits.Length)
    {
      return false;
    }

    var owner = generation.Session.Owner[face];
    return owner >= 0 && generation.FitOwner[face] == owner && generation.Fits[face] is { OtherPerson: >= 0 };
  }

  private static bool IsPortraitShaped(PeopleGeneration generation, int item) =>
      item < generation.AspectRatios.Length && generation.AspectRatios[item] is > 0 and < 1;

  /// <summary>
  /// The portraits after <paramref name="changedItems"/> came into or went out of sight, as
  /// <see cref="PersonPortraits.Build"/> chooses them: a minnex item that came into sight offers its regions and its
  /// photo to the persons in it; when one that went out of sight held a portrait, every portrait is chosen again.
  /// </summary>
  private IReadOnlyDictionary<int, Portrait> MovePortraits(PeopleViews previous, PeopleGeneration generation, List<int> changedItems)
  {
    var shown = new List<int>();
    foreach (var item in changedItems)
    {
      if (previous.Veiled[item] == Veiled[item])
      {
        continue;
      }

      if (!Veiled[item])
      {
        if (HasPicture(item))
        {
          shown.Add(item);
        }

        continue;
      }

      foreach (var presence in session.ItemPeople[item])
      {
        if (previous.Portraits.TryGetValue(presence.Person, out var held) && held.Item == item)
        {
          return BuildPortraits(generation);
        }
      }
    }

    return OfferShownPortraits(previous.Portraits, generation, shown);
  }

  private IReadOnlyDictionary<int, Portrait> MovePortraitsForThumbnails(PeopleViews previous, PeopleGeneration generation)
  {
    var shown = new List<int>();
    for (var item = 1; item < session.Items.Count; item++)
    {
      var before = previous.HasPicture(item);
      var after = HasPicture(item);
      if (before == after)
      {
        continue;
      }

      if (!after)
      {
        return BuildPortraits(generation);
      }

      if (!Veiled[item])
      {
        shown.Add(item);
      }
    }

    return OfferShownPortraits(previous.Portraits, generation, shown);
  }

  private IReadOnlyDictionary<int, Portrait> OfferShownPortraits(IReadOnlyDictionary<int, Portrait> previousPortraits, PeopleGeneration generation, List<int> shown)
  {
    if (shown.Count == 0)
    {
      return previousPortraits;
    }

    var portraits = new Dictionary<int, Portrait>(previousPortraits);
    int PhotoRank(int item) => session.ItemPeople[item].Length == 1 ? (IsPortraitShaped(generation, item) ? 0 : 1) : 2;
    foreach (var item in shown)
    {
      if (session.ItemPeople[item].Length == 0)
      {
        continue;
      }

      foreach (var region in PersonPortraits.RegionsIn(session, item, face => PortraitFitBandOf(generation, face), face => PortraitHasConflictOf(generation, face)))
      {
        if (!portraits.TryGetValue(region.Person, out var held)
            || PersonPortraits.IsBetter(region, held)
            || (!held.IsPhoto && PersonPortraits.SameTier(region, held) && region.Score == held.Score && item < held.Item))
        {
          portraits[region.Person] = region;
        }
      }

      foreach (var presence in session.ItemPeople[item])
      {
        if (!portraits.TryGetValue(presence.Person, out var held))
        {
          portraits[presence.Person] = new Portrait(presence.Person, item, -1, 0, 0, 0, 0, 0);
        }
        else if (held.IsPhoto && (PhotoRank(item) < PhotoRank(held.Item) || (PhotoRank(item) == PhotoRank(held.Item) && item < held.Item)))
        {
          portraits[presence.Person] = held with { Item = item };
        }
      }
    }

    var boxes = session.Faces.Boxes!;
    var shownSet = shown.ToHashSet();
    foreach (var (person, face) in chosenPortraits)
    {
      var item = session.Faces.Item[face];
      if (shownSet.Contains(item) && session.Owner[face] == person)
      {
        var o = face * 4;
        portraits[person] = new Portrait(person, item, face, boxes[o], boxes[o + 1], boxes[o + 2], boxes[o + 3], float.PositiveInfinity);
      }
    }

    return portraits;
  }

  private List<UnknownGroupListing> FindVisibleListings()
  {
    var veiled = Veiled;
    return Listings.Where(listing => listing.ReviewOrder.Any(face =>
    {
      var item = session.Faces.Item[face];
      return !veiled[item] && HasPicture(item);
    })).ToList();
  }

  /// <summary>
  /// The listing of every group of the session, side by side: carried over from <paramref name="previous"/> for a
  /// group object it listed that holds no changed face, described again otherwise.
  /// </summary>
  private static (Dictionary<UnknownFaceGroup, UnknownGroupListing?> Listings, Dictionary<int, UnknownFaceGroup> GroupOfFace, int CarriedOver) DescribeGroups(
      FaceLearningSession session,
      PeopleViews? previous,
      IReadOnlySet<int>? changed)
  {
    var groups = session.Groups;
    var carried = previous is not null && changed is not null;
    var stale = new HashSet<UnknownFaceGroup>(ReferenceEqualityComparer.Instance);
    if (carried)
    {
      foreach (var face in changed!)
      {
        if (previous!.groupOfFace.TryGetValue(face, out var group))
        {
          stale.Add(group);
        }
      }
    }

    var described = new UnknownGroupListing?[groups.Count];
    var kept = 0;
    Parallel.For(0, groups.Count, index =>
    {
      var group = groups[index];
      if (carried && !stale.Contains(group) && previous!.listingOfGroup.TryGetValue(group, out var held))
      {
        described[index] = held;
        Interlocked.Increment(ref kept);
        return;
      }

      var free = group.Keep(session.IsFree);
      described[index] = free is null ? null : UnknownGroupListing.Describe(session, free);
    });

    var listings = new Dictionary<UnknownFaceGroup, UnknownGroupListing?>(groups.Count, ReferenceEqualityComparer.Instance);
    var groupOfFace = new Dictionary<int, UnknownFaceGroup>();
    for (var index = 0; index < groups.Count; index++)
    {
      listings[groups[index]] = described[index];
      foreach (var face in groups[index].Faces)
      {
        groupOfFace[face] = groups[index];
      }
    }

    return (listings, groupOfFace, kept);
  }
}

/// <summary>
/// The people queries (engine contract 3.3): the People page's persons and naming sections, a
/// person, a person's faces by match band, the faces that may be a person, the unknown groups, name
/// candidates, likeness to a selection, the faces of one photo, and the family, household, tree,
/// circle and recurring-place derivations. Faces and photos of minnex items that a hidden person
/// veils are never shown, except on that person's own surfaces. Embeddings never leave the engine.
/// </summary>
internal sealed class PeopleQueries
{
  public const int DefaultPageSize = 200;
  public const int MaxPageSize = 2_000;
  public const int LeadFacesPerGroup = 4;

  private readonly string databasePath;
  private readonly PeopleService people;
  private readonly object viewsGate = new();
  private (PeopleGeneration Generation, PeopleViews Views)? views;
  private (long Stamp, PeopleGeneration Generation, int ItemCount, int[] Items)? outOfSight;
  private (PeopleGeneration Generation, long CheckedStamp, long CheckedAtTicks, long EffectiveStamp, bool[] HasThumbnail, List<int> Missing)? thumbnails;
  private volatile bool sightKept;
  private volatile bool thumbsKept;
  private int outOfSightReads;

  public PeopleQueries(string databasePath, PeopleService people)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.people = people ?? throw new ArgumentNullException(nameof(people));
    people.Warming = Warm;
  }

  /// <summary>
  /// The views of the current learning state, worked out when the state, the photos out of sight, or
  /// thumbnail availability for previously un-thumbnailed items changed since. The time index of name
  /// candidates depends only on the minnex items, so it lasts as long as the state.
  /// </summary>
  public PeopleViews Views(PeopleGeneration generation)
  {
    var stamp = SightStamp();
    var thumbStamp = ThumbnailStamp();
    var (hasThumbnail, effectiveThumbStamp) = ResolveThumbnails(generation, thumbStamp);
    lock (viewsGate)
    {
      if (views is { } held
          && ReferenceEquals(held.Generation, generation)
          && held.Views.Version == generation.Version
          && held.Views.SightStamp == stamp
          && held.Views.ThumbnailStamp == effectiveThumbStamp)
      {
        return held.Views;
      }

      var outOfSight = OutOfSight(generation, stamp);
      if (views is { } same && ReferenceEquals(same.Generation, generation) && same.Views.Version == generation.Version)
      {
        var moved = same.Views;
        if (moved.SightStamp != stamp)
        {
          moved = moved.WithOutOfSight(generation, outOfSight, stamp);
        }

        if (moved.ThumbnailStamp != effectiveThumbStamp)
        {
          moved = moved.WithThumbnails(generation, hasThumbnail, effectiveThumbStamp);
        }

        views = (generation, moved);
        return moved;
      }

      var previous = views is { } earlier && ReferenceEquals(earlier.Generation, generation) ? earlier.Views : null;
      var changed = previous is null ? null : generation.ChangedSince(previous.Version);
      var computed = new PeopleViews(
          generation,
          previous?.TimeIndex ?? new PeopleTimeIndex(generation.Session.Items),
          changed is null ? null : previous,
          changed,
          outOfSight,
          stamp,
          hasThumbnail,
          effectiveThumbStamp);
      views = (generation, computed);
      return computed;
    }
  }

  /// <summary>How many times the minnex items out of sight were read from the library, for measurements.</summary>
  public int OutOfSightReads => outOfSightReads;

  /// <summary>The newest rowid written to <c>thumbnail_artifacts</c>; −1 when the table does not exist.</summary>
  public long ThumbnailStamp()
  {
    if (!thumbsKept)
    {
      using var probe = PipelineSqlite.OpenRead(databasePath);
      using var command = probe.CreateCommand();
      command.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'thumbnail_artifacts');";
      if (command.ExecuteScalar() is not long found || found != 1)
      {
        return -1;
      }

      thumbsKept = true;
    }

    using var connection = PipelineSqlite.OpenRead(databasePath);
    return PeopleInputs.ReadThumbnailStamp(connection);
  }

  private const int ThumbnailRefreshChunkSize = 10_000;
  private const int ThumbnailThrottleThreshold = 500;
  private const long ThumbnailThrottleMs = 2_000;

  private (bool[] HasThumbnail, long EffectiveStamp) ResolveThumbnails(PeopleGeneration generation, long thumbStamp)
  {
    (int Item, string Id)[]? toCheck = null;
    lock (viewsGate)
    {
      if (thumbnails is not { } state || !ReferenceEquals(state.Generation, generation))
      {
        var initial = (bool[])generation.HasThumbnail.Clone();
        var missing = new List<int>();
        for (var item = 1; item < initial.Length; item++)
        {
          if (!initial[item])
          {
            missing.Add(item);
          }
        }

        state = (generation, generation.ThumbnailStamp, 0L, generation.ThumbnailStamp, initial, missing);
        thumbnails = state;
      }

      if (thumbStamp < 0 || state.Missing.Count == 0 || state.CheckedStamp == thumbStamp)
      {
        return (state.HasThumbnail, state.EffectiveStamp);
      }

      var now = Environment.TickCount64;
      if (state.Missing.Count > ThumbnailThrottleThreshold && state.CheckedAtTicks != 0 && now - state.CheckedAtTicks < ThumbnailThrottleMs)
      {
        return (state.HasThumbnail, state.EffectiveStamp);
      }

      toCheck = state.Missing.Select(item => (item, generation.ItemId(item))).ToArray();
    }

    var newlyReady = new List<int>();
    foreach (var chunk in toCheck.Chunk(ThumbnailRefreshChunkSize))
    {
      using var connection = PipelineSqlite.OpenRead(databasePath);
      var readyIds = PeopleInputs.ReadItemsWithThumbnails(connection, chunk.Select(entry => entry.Id).ToArray());
      foreach (var (item, id) in chunk)
      {
        if (readyIds.Contains(id))
        {
          newlyReady.Add(item);
        }
      }
    }

    lock (viewsGate)
    {
      if (thumbnails is not { } latest || !ReferenceEquals(latest.Generation, generation))
      {
        return (generation.HasThumbnail, generation.ThumbnailStamp);
      }

      var now = Environment.TickCount64;
      var anyNew = false;
      foreach (var item in newlyReady)
      {
        if (item > 0 && item < latest.HasThumbnail.Length && !latest.HasThumbnail[item])
        {
          anyNew = true;
          break;
        }
      }

      if (!anyNew)
      {
        thumbnails = (generation, thumbStamp, now, latest.EffectiveStamp, latest.HasThumbnail, latest.Missing);
        return (latest.HasThumbnail, latest.EffectiveStamp);
      }

      var updated = (bool[])latest.HasThumbnail.Clone();
      foreach (var item in newlyReady)
      {
        if (item > 0 && item < updated.Length)
        {
          updated[item] = true;
        }
      }

      var remaining = latest.Missing.Where(item => item > 0 && item < updated.Length && !updated[item]).ToList();
      thumbnails = (generation, thumbStamp, now, thumbStamp, updated, remaining);
      return (updated, thumbStamp);
    }
  }

  /// <summary>The sight stamp of the library; −1 for a library without sensitivity assessments.</summary>
  public long SightStamp()
  {
    if (!sightKept)
    {
      using var probe = PipelineSqlite.OpenRead(databasePath);
      using var command = probe.CreateCommand();
      command.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'item_sight_stamp');";
      if (command.ExecuteScalar() is not long found || found != 1)
      {
        return -1;
      }

      sightKept = true;
    }

    using var connection = PipelineSqlite.OpenRead(databasePath);
    return AiSchema.ReadSightStamp(connection);
  }

  /// <summary>
  /// The minnex item numbers of the learning state that are out of sight, in ascending order: sensitive
  /// under the library's settings, or without an assessment and kept out as a flagged photo is. An assessment or a
  /// change of the settings does not change the learning state, so they are kept by the sight stamp and read again
  /// only when it moved, or for a learning state with other minnex items. Call it under the views' gate.
  /// </summary>
  private int[] OutOfSight(PeopleGeneration generation, long stamp)
  {
    if (outOfSight is { } kept && kept.Stamp == stamp && ReferenceEquals(kept.Generation, generation) && kept.ItemCount == generation.ItemCount)
    {
      return kept.Items;
    }

    var items = new List<int>();
    var count = generation.ItemCount;
    if (stamp >= 0)
    {
      Interlocked.Increment(ref outOfSightReads);
      using var connection = PipelineSqlite.OpenRead(databasePath);
      using var command = connection.CreateCommand();
      // A minnex item in several parts is counted once below.
      command.CommandText = $"""
          SELECT minnex_item_id FROM item_sensitivity WHERE out_of_sight = 1
          UNION ALL
          SELECT unchecked.id FROM ({ShownItems.UncheckedKeptOutSet}) AS unchecked
          UNION ALL
          SELECT minnex_item_id FROM left_out_photos
          UNION ALL
          {ShownItems.AppleHiddenPhotos};
          """;
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        if (generation.ItemOrdinal(reader.GetString(0)) is var item and > 0 && item < count)
        {
          items.Add(item);
        }
      }
    }

    items.Sort();
    var distinct = items.Count == 0 ? Array.Empty<int>() : items.Where((item, index) => index == 0 || items[index - 1] != item).ToArray();
    outOfSight = (stamp, generation, count, distinct);
    return distinct;
  }

  /// <summary>
  /// Works out the views ahead of the next query, after the learning state changed, and starts working out again the
  /// answers of library-wide work that were asked for before.
  /// </summary>
  public void Warm()
  {
    people.Read(generation => Views(generation));
    if (circles.Asked)
    {
      using var connection = PipelineSqlite.OpenRead(databasePath);
      var (key, wait) = CirclesKey(connection);
      circles.Refresh(key, wait, () => ComputeCircles(false));
    }

    if (cameraCircles.Asked)
    {
      using var connection = PipelineSqlite.OpenRead(databasePath);
      var (key, wait) = CirclesKey(connection);
      cameraCircles.Refresh(key, wait, () => ComputeCircles(true));
    }

    if (placesGo.Asked)
    {
      using var connection = PipelineSqlite.OpenRead(databasePath);
      var (key, wait) = PlacesGoKey(connection);
      placesGo.Refresh(key, wait, ComputePlacesGo);
    }
  }

  /// <summary>How many times the circles were worked out, for measurements.</summary>
  public int CirclesComputations => circles.Computations;

  /// <summary>How many times the places people go were worked out, for measurements.</summary>
  public int PlacesGoComputations => placesGo.Computations;

  /// <summary>
  /// A stamp that moves with every change the user makes to who is who: answers about faces, persons, their links,
  /// dates, homes and workplaces, places of their own, the places they said are none, and who the user is. It is the
  /// number of the latest such change set, looked for only among the change sets written since the last look.
  /// </summary>
  private long UserPeopleStamp(SqliteConnection connection)
  {
    var head = PeopleInputs.ReadIntentCursor(connection);
    long after;
    lock (userStampGate)
    {
      if (head <= userStamp.Head)
      {
        return userStamp.Stamp;
      }

      after = userStamp.Head;
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT s.rowid FROM intent_change_sets AS s
        WHERE s.rowid > $after AND s.rowid <= $head AND s.origin = 'user'
          AND EXISTS (
            SELECT 1 FROM intent_changes AS c
            WHERE c.change_set_id = s.id
              AND (c.target_kind IN ('face', 'face_pair', 'person', 'person_pair', 'person_date', 'home', 'home_stay', 'workplace', 'workplace_site', 'workplace_stint', 'user_place', 'recurring_place_dismissal')
                   OR (c.target_kind = 'minnex_item' AND c.field IN ('collage', 'collage_rejection'))
                   OR (c.target_kind = 'library_setting' AND c.target_id = $me)))
        ORDER BY s.rowid DESC
        LIMIT 1;
        """;
    command.Parameters.AddWithValue("$after", after);
    command.Parameters.AddWithValue("$head", head);
    command.Parameters.AddWithValue("$me", IntentSettings.Me);
    var found = command.ExecuteScalar() is long rowid ? rowid : 0;
    lock (userStampGate)
    {
      if (head > userStamp.Head)
      {
        userStamp = (head, Math.Max(userStamp.Stamp, found));
      }

      return Math.Max(userStamp.Stamp, found);
    }
  }

  private readonly object userStampGate = new();
  private (long Head, long Stamp) userStamp;

  /// <summary>The short names of the persons the People page knows, worked out once per version.</summary>
  private static IReadOnlyDictionary<int, string> ShortNamesOf(PeopleGeneration generation, PeopleViews view) =>
      view.RememberForVersion("shortNames", () => ShortNames(generation, ShownPersons(generation, view)));

  /// <summary>Per person, the face rows they own in ascending order, as offsets into one list: worked out once per version.</summary>
  private sealed record OwnedFaces(int[] Offsets, int[] Rows);

  private static OwnedFaces OwnedIndex(PeopleGeneration generation, PeopleViews view) =>
      view.RememberForVersion("owned", () =>
      {
        var owner = generation.Session.Owner;
        var persons = Math.Max(generation.Persons.Count, view.Hidden.Length);
        var offsets = new int[persons + 1];
        foreach (var person in owner)
        {
          if (person >= 0 && person < persons)
          {
            offsets[person + 1]++;
          }
        }

        for (var person = 0; person < persons; person++)
        {
          offsets[person + 1] += offsets[person];
        }

        var rows = new int[offsets[persons]];
        var next = offsets[..^1];
        for (var row = 0; row < owner.Length; row++)
        {
          if (owner[row] >= 0 && owner[row] < persons)
          {
            rows[next[owner[row]]++] = row;
          }
        }

        return new OwnedFaces(offsets, rows);
      });

  /// <summary>One person's faces as the Faces tab shows them: tiles with their fit, least sure first, and the count per band.</summary>
  private sealed record PersonFaceList(List<(int[] Tile, FaceFit Fit)> Tiles, Dictionary<string, int> Bands);

  /// <summary>
  /// A person's faces that are not in a minnex item veiled for them, folded into tiles with how well each fits, in band
  /// order: worked out once per version and sight for the persons asked most recently.
  /// </summary>
  private static PersonFaceList FacesOf(PeopleGeneration generation, PeopleViews view, int person) =>
      view.Remember(string.Create(CultureInfo.InvariantCulture, $"faces:{person}"), () =>
      {
        var session = generation.Session;
        var index = OwnedIndex(generation, view);
        var owned = new List<int>();
        if (person + 1 < index.Offsets.Length)
        {
          for (var at = index.Offsets[person]; at < index.Offsets[person + 1]; at++)
          {
            if (!view.IsVeiledFor(generation, session.Faces.Item[index.Rows[at]], person))
            {
              owned.Add(index.Rows[at]);
            }
          }
        }

        var fits = PersonFaceReview.FitOf(session, person, owned).ToDictionary(fit => fit.Face);
        var tiles = Tiles(generation, owned)
            .Select(tile => (Tile: tile, Fit: fits[tile[0]]))
            .OrderBy(entry => BandOrder(entry.Fit.Band))
            .ThenBy(entry => LookAgainPriority(entry.Fit))
            .ThenBy(entry => LookAgainSeverity(entry.Fit))
            .ThenBy(entry => entry.Fit.Likeness)
            .ThenBy(entry => entry.Tile[0])
            .ToList();
        var bands = new Dictionary<string, int>(StringComparer.Ordinal) { ["look"] = 0, ["maybe"] = 0, ["auto"] = 0, ["sure"] = 0 };
        foreach (var (_, fit) in tiles)
        {
          bands[PeopleWrites.BandKey(fit.Band)]++;
        }

        return new PersonFaceList(tiles, bands);
      });

  /// <summary>The faces that may be a person, not in a minnex item veiled for them: worked out once per version and sight.</summary>
  private static List<int> SuggestedFaces(PeopleGeneration generation, PeopleViews view, int person) =>
      view.Remember(string.Create(CultureInfo.InvariantCulture, $"suggested:{person}"), () =>
      {
        var session = generation.Session;
        return PersonFaceReview.SuggestedFacesFor(session, person, view.Listings, view.OwnedBy(person))
            .Where(row => !view.IsVeiledFor(generation, session.Faces.Item[row], person) && view.HasPicture(session.Faces.Item[row]))
            .ToList();
      });

  /// <summary>
  /// <c>people.list</c>: the persons of the People page and the naming counts. Without a group it lists everyone the
  /// page knows (for finding a name); <paramref name="group"/> <c>everyone</c> lists those in photos you can see, which
  /// the circle chips count, <c>noPhotos</c> those in none (such as people named in files of an undone import) and
  /// <c>hidden</c> the people you hid.
  /// </summary>
  public JsonObject List(string? circle, bool favourites, bool noCircle, int offset, int limit, string? group = null, CancellationToken cancellationToken = default)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var registry = PeopleRegistry.Read(connection);
    cancellationToken.ThrowIfCancellationRequested();
    return people.Read(generation =>
    {
      cancellationToken.ThrowIfCancellationRequested();
      var view = Views(generation);
      var graph = registry.Graph(generation);
      var me = generation.PersonOrdinal(registry.Me);
      var shown = ShownPersons(generation, view);
      var names = ShortNamesOf(generation, view);
      bool Hidden(int person) => generation.Person(person)!.Hidden;
      bool InPhotos(int person) => person < view.PhotoCounts.Length && view.PhotoCounts[person] > 0;
      var everyone = shown.Where(person => !Hidden(person) && InPhotos(person)).ToList();
      var withoutPhotos = shown.Count(person => !Hidden(person) && !InPhotos(person));
      var hiddenCount = shown.Count(Hidden);
      var listed = group switch
      {
        "everyone" => everyone,
        "noPhotos" => shown.Where(person => !Hidden(person) && !InPhotos(person)).ToList(),
        "hidden" => shown.Where(Hidden).ToList(),
        _ => shown,
      };
      var chips = new Dictionary<string, int>(StringComparer.Ordinal) { ["All"] = everyone.Count, ["Family"] = 0, ["Friends"] = 0, ["Work"] = 0 };
      var favouriteCount = 0;
      var inNoCircle = 0;
      foreach (var person in everyone)
      {
        var id = generation.PersonId(person)!;
        var circles = registry.Circles.GetValueOrDefault(id);
        if (circles is null || circles.Count == 0)
        {
          inNoCircle++;
        }
        else
        {
          foreach (var name in circles)
          {
            chips[name] = chips.GetValueOrDefault(name) + 1;
          }
        }

        favouriteCount += generation.Person(person)!.Favourite ? 1 : 0;
      }

      var selected = listed
          .Where(person =>
          {
            var id = generation.PersonId(person)!;
            var circles = registry.Circles.GetValueOrDefault(id) ?? new List<string>();
            return (circle is null || circles.Contains(circle, StringComparer.Ordinal))
                && (!favourites || generation.Person(person)!.Favourite)
                && (!noCircle || circles.Count == 0);
          })
          .OrderByDescending(person => person == me)
          .ThenByDescending(person => generation.Person(person)!.Favourite)
          .ThenByDescending(person => person < view.PhotoCounts.Length ? view.PhotoCounts[person] : 0)
          .ThenBy(person => generation.PersonId(person), StringComparer.Ordinal)
          .ToList();
      var page = new JsonArray();
      foreach (var person in selected.Skip(offset).Take(limit))
      {
        page.Add(PersonJson(generation, view, registry, graph, person, me, names));
      }

      var chipList = new JsonArray();
      foreach (var (name, count) in chips)
      {
        chipList.Add(new JsonObject { ["circle"] = name, ["count"] = count });
      }

      chipList.Add(new JsonObject { ["circle"] = "favourites", ["count"] = favouriteCount });
      chipList.Add(new JsonObject { ["circle"] = "none", ["count"] = inNoCircle });
      return new JsonObject
      {
        ["version"] = generation.Version,
        ["naming"] = NamingJson(view.Naming, ToName(generation, view), Sidecar.SuggestedFaces.Of(generation, view).FacesToConfirm, everyone.Count, generation.Session.Intents.AutomaticNaming),
        ["chips"] = chipList,
        ["groups"] = new JsonObject { ["noPhotos"] = withoutPhotos, ["hidden"] = hiddenCount },
        ["people"] = page,
        ["page"] = new JsonObject { ["offset"] = offset, ["limit"] = limit, ["total"] = selected.Count },
      };
    });
  }

  /// <summary>
  /// Every workplace the library knows, with its sites and the people who worked there: what a new workplace place can
  /// belong to. A person the user hid is left out, and a workplace known only through hidden people is not listed.
  /// </summary>
  public JsonObject Workplaces()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var registry = PeopleRegistry.Read(connection);
    return people.Read(generation =>
    {
      var view = Views(generation);
      bool Hidden(string? personId) => personId is not null && generation.PersonOrdinal(personId) is var ordinal and >= 0 && ordinal < view.Hidden.Length && view.Hidden[ordinal];
      var list = new JsonArray();
      foreach (var workplace in registry.Workplaces.Where(workplace => !string.IsNullOrWhiteSpace(workplace.Name)))
      {
        var stints = workplace.Stints.Where(stint => !Hidden(stint.PersonId)).ToArray();
        if (stints.Length == 0 && workplace.Stints.Count > 0)
        {
          continue;
        }

        list.Add(new JsonObject
        {
          ["id"] = workplace.Id,
          ["name"] = workplace.Name,
          ["type"] = workplace.Type,
          ["sites"] = new JsonArray(workplace.Sites.Where(site => site.Latitude is not null && site.Longitude is not null)
              .Select(site => (JsonNode)new JsonObject { ["id"] = site.Id, ["latitude"] = site.Latitude, ["longitude"] = site.Longitude, ["label"] = site.Label, ["kind"] = site.Kind }).ToArray()),
          ["people"] = new JsonArray(stints.Select(stint => (JsonNode)new JsonObject { ["personId"] = stint.PersonId, ["from"] = stint.From, ["to"] = stint.To }).ToArray()),
        });
      }

      return new JsonObject { ["workplaces"] = list };
    });
  }

  /// <summary>
  /// Every physical place (home, cabin, school, etc.) the library knows, with its visible resident stays and shown
  /// photo counts: used to detect and reuse existing addresses instead of creating duplicates.
  /// </summary>
  public JsonObject Homes()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var registry = PeopleRegistry.Read(connection);
    var photoCounts = HomePhotoCounts(connection, registry.Homes.Select(home => home.Id).ToArray());
    return people.Read(generation =>
    {
      var view = Views(generation);
      bool Concealed(string? personId) => personId is not null && generation.PersonOrdinal(personId) is var ordinal and >= 0 && ordinal < view.Hidden.Length && view.Hidden[ordinal];
      var list = new JsonArray();
      foreach (var home in registry.Homes)
      {
        var visibleStays = home.Stays.Where(stay => !Concealed(stay.PersonId)).ToArray();
        if (visibleStays.Length == 0)
        {
          continue;
        }

        list.Add(HomeJson(home, Concealed, photoCounts));
      }

      return new JsonObject { ["homes"] = list };
    });
  }

  /// <summary>
  /// <c>people.whereabouts</c>: the named persons the user did not hide who have a home (their own, or one they lived
  /// in) or worked somewhere, each with those homes and workplaces, in one read: what the people map draws. The answer
  /// is kept as text until people, their records or what is out of sight change.
  /// </summary>
  public string Whereabouts()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    people.EnsureLoaded();
    people.CatchUp();
    var key = string.Create(CultureInfo.InvariantCulture, $"{people.Version}|{PeopleInputs.ReadIntentCursor(connection)}|{SightStamp()}");
    lock (whereaboutsGate)
    {
      if (whereabouts is { } kept && kept.Key == key)
      {
        return kept.Json;
      }
    }

    var registry = PeopleRegistry.Read(connection);
    var json = people.Read(generation =>
    {
      var view = Views(generation);
      var me = generation.PersonOrdinal(registry.Me);
      var shortNames = ShortNamesOf(generation, view);
      bool Concealed(string? other) => other is not null && generation.PersonOrdinal(other) is var ordinal and >= 0 && ordinal < view.Hidden.Length && view.Hidden[ordinal];
      var homesOf = new Dictionary<string, List<StoredHome>>(StringComparer.Ordinal);
      foreach (var home in registry.Homes)
      {
        foreach (var personId in home.Stays.Select(stay => stay.PersonId).Where(personId => !Concealed(personId)).Distinct(StringComparer.Ordinal))
        {
          (homesOf.TryGetValue(personId, out var list) ? list : homesOf[personId] = new List<StoredHome>()).Add(home);
        }
      }

      var workplacesOf = new Dictionary<string, List<StoredWorkplace>>(StringComparer.Ordinal);
      foreach (var workplace in registry.Workplaces)
      {
        foreach (var personId in workplace.Stints.Select(stint => stint.PersonId).Distinct(StringComparer.Ordinal))
        {
          (workplacesOf.TryGetValue(personId, out var list) ? list : workplacesOf[personId] = new List<StoredWorkplace>()).Add(workplace);
        }
      }

      var result = new JsonArray();
      foreach (var person in ShownPersons(generation, view))
      {
        var id = generation.PersonId(person)!;
        var record = generation.Person(person)!;
        var homes = homesOf.GetValueOrDefault(id);
        var workplaces = workplacesOf.GetValueOrDefault(id);
        if (!IsShown(generation, person) || record.Name is null || (homes is null && workplaces is null))
        {
          continue;
        }

        var card = CardJson(generation, view, person, me, shortNames);
        card["born"] = record.Born;
        card["died"] = record.Died;
        card["homes"] = new JsonArray((homes ?? new List<StoredHome>()).Select(home => (JsonNode)HomeJson(home, Concealed)).ToArray());
        card["workplaces"] = new JsonArray((workplaces ?? new List<StoredWorkplace>()).Select(workplace => (JsonNode)WorkplaceJson(workplace, id)).ToArray());
        result.Add(card);
      }

      return new JsonObject { ["version"] = generation.Version, ["people"] = result }.ToJsonString();
    });
    lock (whereaboutsGate)
    {
      whereabouts = (key, json);
    }

    return json;
  }

  private readonly object whereaboutsGate = new();
  private (string Key, string Json)? whereabouts;

  /// <summary>
  /// <c>people.cards</c>: the name, short name and portrait of each person asked for, from the learning state in
  /// memory. An id of a person merged into another answers with the person it went into, with <c>resolvedFrom</c>
  /// naming the id asked for; an unknown id is left out.
  /// </summary>
  public JsonObject Cards(IReadOnlyList<string> personIds)
  {
    string? meId;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      meId = PeopleInputs.ReadMe(connection);
    }

    return people.Read(generation =>
    {
      var view = Views(generation);
      var shortNames = ShortNamesOf(generation, view);
      var me = generation.PersonOrdinal(meId);
      var cards = new JsonArray();
      foreach (var personId in personIds.Distinct(StringComparer.Ordinal))
      {
        var person = generation.PersonOrdinal(personId);
        if (person < 0 || generation.Person(person) is null)
        {
          continue;
        }

        var card = CardJson(generation, view, person, me, shortNames);
        if (generation.PersonId(person) != personId)
        {
          card["resolvedFrom"] = personId;
        }

        cards.Add(card);
      }

      return new JsonObject { ["version"] = generation.Version, ["people"] = cards };
    });
  }

  /// <summary>
  /// <c>people.get</c>: one person with statistics, links, derived in-laws, dates, homes, workplaces and suggestions;
  /// null when unknown. <paramref name="core"/> leaves out what is worked out over their photos and faces (statistics,
  /// face counts) and the family suggestions: what a page needs that only names a person or shows their homes.
  /// </summary>
  public JsonObject? Get(string personId, bool core = false)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var registry = PeopleRegistry.Read(connection);
    return people.Read(generation =>
    {
      var person = generation.PersonOrdinal(personId);
      if (person < 0)
      {
        return null;
      }

      var view = Views(generation);
      var graph = registry.Graph(generation);
      var me = generation.PersonOrdinal(registry.Me);
      var names = ShortNamesOf(generation, view);
      var result = PersonJson(generation, view, registry, graph, person, me, names);
      AddKind(connection, generation, result, person, names);
      result["resolvedFrom"] = generation.PersonId(person) == personId ? null : personId;
      var hidden = new HashSet<int>(Enumerable.Range(0, view.Hidden.Length).Where(ordinal => view.Hidden[ordinal]));
      if (!core)
      {
        var statistics = PersonStatistics.For(
            generation.Session,
            person,
            item => view.IsVeiledFor(generation, item, person),
            hiddenPersons: hidden,
            placesOf: items => PlaceNames(connection, generation, items),
            fitBandOf: face => PeopleViews.PortraitFitBandOf(generation, face),
            hasConflictOf: face => PeopleViews.PortraitHasConflictOf(generation, face));
        var statsObj = new JsonObject
        {
          ["photoCount"] = statistics.PhotoCount,
          ["firstYear"] = statistics.FirstYear,
          ["lastYear"] = statistics.LastYear,
          ["oftenWith"] = new JsonArray(statistics.OftenWith.Select(entry => (JsonNode)new JsonObject { ["personId"] = generation.PersonId(entry.Person), ["count"] = entry.Count }).ToArray()),
          ["places"] = new JsonArray(statistics.Places.Select(entry => (JsonNode)new JsonObject { ["id"] = entry.Id, ["name"] = entry.Name, ["count"] = entry.Count }).ToArray()),
          ["years"] = new JsonArray(statistics.Years.Select(year => (JsonNode)new JsonObject
          {
            ["year"] = year.Year,
            ["count"] = year.Count,
            ["minnexItemId"] = year.Item >= 0 ? generation.ItemId(year.Item) : null,
            ["faceId"] = year.Face is { Face: >= 0 } face ? generation.FaceIds[face.Face] : null,
            ["box"] = year.Face is { } portrait ? Box(portrait.CentreX, portrait.CentreY, portrait.Width, portrait.Height) : null,
          }).ToArray()),
        };
        var personRecord = generation.Person(person);
        if (personRecord is { IsPet: false })
        {
          var personIdCanonical = generation.PersonId(person)!;
          var itemStages = FaceLifeStages.ReadPersonItemStages(
              connection,
              personIdCanonical,
              LifeDate.Parse(personRecord.Born),
              itemId => generation.ItemOrdinal(itemId) is var ord and >= 0 && !view.IsVeiledFor(generation, ord, person));
          var stageCounts = new Dictionary<string, int>(StringComparer.Ordinal);
          foreach (var stage in itemStages.Values)
          {
            stageCounts[stage] = stageCounts.GetValueOrDefault(stage) + 1;
          }

          statsObj["lifeStages"] = new JsonArray(FaceLifeStages.Ordered
              .Select(stage => (JsonNode)new JsonObject
              {
                ["key"] = stage.Key,
                ["label"] = stage.Label,
                ["count"] = stageCounts.GetValueOrDefault(stage.Key),
              })
              .ToArray());

          if (string.IsNullOrWhiteSpace(personRecord.Born)
              && EstimateBirthYear(connection, generation, view, person, personIdCanonical) is { } estBorn)
          {
            result["estimatedBorn"] = new JsonObject
            {
              ["year"] = estBorn.Year,
              ["sd"] = estBorn.Sd,
              ["sampleCount"] = estBorn.SampleCount,
            };
          }
        }

        result["statistics"] = statsObj;
      }

      var id = generation.PersonId(person)!;
      // Another person the user hid is left out of the page as if never linked: their links, dates and homes.
      bool Concealed(string? other) => other is not null && generation.PersonOrdinal(other) is var ordinal and >= 0 && ordinal != person && ordinal < view.Hidden.Length && view.Hidden[ordinal];
      result["links"] = new JsonArray(registry.Links
          .Where(link => (link.A == id || link.B == id) && !Concealed(link.A) && !Concealed(link.B))
          .Select(link => (JsonNode)new JsonObject
          {
            ["personId"] = link.A == id ? link.B : link.A,
            // What the other person is to this one: the stored kind read from the right side.
            ["kind"] = link.B == id ? link.Kind : InverseKey(link.Kind),
            ["how"] = link.How,
          })
          .ToArray());
      result["inLaws"] = new JsonArray(graph.InLawsOf(person)
          .Where(inLaw => !hidden.Contains(inLaw.Person) && !hidden.Contains(inLaw.Through))
          .Select(inLaw => (JsonNode)new JsonObject
          {
            ["personId"] = generation.PersonId(inLaw.Person),
            ["kind"] = RelationshipKinds.KeyOf(inLaw.Kind),
            ["throughPersonId"] = generation.PersonId(inLaw.Through),
          })
          .ToArray());
      // The family links that contradict each other and one of which is this person's, the likeliest mistake first.
      result["familyConflicts"] = ConflictsJson(generation, registry, conflict => conflict.Links.Any(link => link.A == person || link.B == person), hidden.Contains);
      result["dates"] = new JsonArray(registry.Dates
          .Where(date => (date.PersonId == id || date.WithPersonId == id) && !Concealed(date.PersonId) && !Concealed(date.WithPersonId))
          .Select(date => (JsonNode)new JsonObject { ["id"] = date.Id, ["personId"] = date.PersonId, ["withPersonId"] = date.WithPersonId, ["kind"] = date.Kind, ["date"] = date.Date, ["label"] = date.Label })
          .ToArray());
      var personHomes = registry.Homes
          .Where(home => home.Stays.Any(stay => stay.PersonId == id))
          .ToArray();
      var photoCounts = HomePhotoCounts(connection, personHomes.Select(home => home.Id).ToArray());
      result["homes"] = new JsonArray(personHomes
          .Select(home => (JsonNode)HomeJson(home, Concealed, photoCounts))
          .ToArray());
      result["workplaces"] = new JsonArray(registry.Workplaces
          .Where(workplace => workplace.Stints.Any(stint => stint.PersonId == id))
          .Select(workplace => (JsonNode)WorkplaceJson(workplace, id))
          .ToArray());
      if (!core)
      {
        result["familySuggestions"] = new JsonArray(FamilySuggestionsOf(generation, registry)
            .Where(suggestion => suggestion.A == person || suggestion.B == person)
            .Select(suggestion => (JsonNode)FamilySuggestionJson(generation, suggestion))
            .ToArray());
        // The counts of the Faces tab and the suggestion bar, from the same faces they show; the photos are those the
        // person is not in yet (a face may be in a photo the files tag them in).
        var faces = FacesOf(generation, view, person);
        var suggested = SuggestedFaces(generation, view, person);
        result["faceCounts"] = new JsonObject
        {
          ["faceTiles"] = faces.Tiles.Count,
          ["lookAgainTiles"] = faces.Bands["look"],
          ["suggestedFaces"] = suggested.Count,
          ["suggestedItems"] = NamingSummary.ItemsWithout(generation.Session, person, suggested),
        };
      }

      result["version"] = generation.Version;
      return result;
    });
  }

  /// <summary>
  /// <c>people.faces</c>: a person's faces as tiles (twins folded), each with its match strength
  /// and band. With no band, the least sure first: Look again, Probably, Named for you, Sure. Reading the
  /// <c>look</c> band returns most-likely-wrong faces first (strongest other-person conflict margin, then lowest
  /// likeness); settled bands (<c>maybe</c>, <c>auto</c>, <c>sure</c>) return strongest match first.
  /// </summary>
  public JsonObject? Faces(string personId, string? band, int offset, int limit) => people.Read(generation =>
  {
    var person = generation.PersonOrdinal(personId);
    if (person < 0)
    {
      return null;
    }

    var view = Views(generation);
    var list = FacesOf(generation, view, person);
    var (start, count) = band is null ? (0, list.Tiles.Count) : BandSlice(list, band);
    var set = SetOfPerson(generation, person, list);
    return new JsonObject
    {
      ["personId"] = generation.PersonId(person),
      ["version"] = generation.Version,
      ["kind"] = FaceSets.KindOf(set.Kind),
      ["sure"] = Round(set.SureFrom),
      ["lookAgain"] = Round(set.LookAgainBelow),
      ["bands"] = BandsJson(list),
      ["tiles"] = band is null
          ? FaceTilesJson(generation, person, list, start + Math.Min(offset, count), Math.Min(limit, Math.Max(0, count - offset)))
          : FaceTilesJson(generation, person, list, start, count, offset, limit, strongestFirst: !string.Equals(band, "look", StringComparison.Ordinal)),
      ["page"] = new JsonObject { ["offset"] = offset, ["limit"] = limit, ["total"] = count },
    };
  });

  /// <summary>
  /// <c>people.faces</c> for the first screen of the Faces tab: the first tiles of each band asked for, with each band's
  /// total, in one read (<c>lists.look</c>: <c>{ tiles, total }</c>, most-likely-wrong first; settled bands strongest first).
  /// </summary>
  public JsonObject? FacesByBand(string personId, IReadOnlyList<(string Band, int First)> bands) => people.Read(generation =>
  {
    var person = generation.PersonOrdinal(personId);
    if (person < 0)
    {
      return null;
    }

    var view = Views(generation);
    var list = FacesOf(generation, view, person);
    var lists = new JsonObject();
    foreach (var (band, first) in bands)
    {
      var (start, count) = BandSlice(list, band);
      lists[band] = new JsonObject { ["tiles"] = FaceTilesJson(generation, person, list, start, count, 0, first, strongestFirst: !string.Equals(band, "look", StringComparison.Ordinal)), ["total"] = count };
    }

    var set = SetOfPerson(generation, person, list);
    return new JsonObject
    {
      ["personId"] = generation.PersonId(person),
      ["version"] = generation.Version,
      ["kind"] = FaceSets.KindOf(set.Kind),
      ["sure"] = Round(set.SureFrom),
      ["lookAgain"] = Round(set.LookAgainBelow),
      ["bands"] = BandsJson(list),
      ["lists"] = lists,
    };
  });

  /// <summary>
  /// The learning set whose thresholds a person's Faces tab reads: the person set for a person; for a pet the set of
  /// its species, else the set of the first face it owns, else the cat set (an animal's, with no face to read it).
  /// </summary>
  private static FaceLearningSet SetOfPerson(PeopleGeneration generation, int person, PersonFaceList list)
  {
    var learning = generation.Person(person)?.Learning;
    if (learning is not { Pet: true } pet)
    {
      return generation.Session.Sets[(int)FaceSetKind.Person];
    }

    var set = pet.Species ?? (list.Tiles.Count > 0 ? generation.Session.Faces.SetOf(list.Tiles[0].Fit.Face) : FaceSetKind.Cat);
    return generation.Session.Sets[(int)set];
  }

  /// <summary>
  /// The kind of a person as the routes give it, <c>person</c> or <c>animal</c>; for a pet its species, the label of the
  /// species, its owners (with the short names the page uses) and, when no face of it is its portrait, its cover photo.
  /// </summary>
  private static void AddKind(SqliteConnection connection, PeopleGeneration generation, JsonObject result, int person, IReadOnlyDictionary<int, string> shortNames)
  {
    var record = generation.Person(person)!;
    result["kind"] = record.IsPet ? "animal" : "person";
    if (!record.IsPet)
    {
      return;
    }

    result["species"] = record.Species;
    result["speciesLabel"] = PetSpecies.Label(record.Species);
    var owners = new JsonArray();
    foreach (var (ownerId, name) in PetQueries.OwnersOf(connection, record.Id))
    {
      var owner = generation.PersonOrdinal(ownerId);
      owners.Add(new JsonObject { ["personId"] = ownerId, ["name"] = name, ["shortName"] = owner >= 0 ? shortNames.GetValueOrDefault(owner) ?? name : name });
    }

    result["owners"] = owners;
    if (result["portrait"] is not JsonObject { } portrait || portrait["faceId"] is null)
    {
      if (PetQueries.CoverOf(connection, record.Id) is { } cover)
      {
        result["portrait"] = new JsonObject { ["minnexItemId"] = cover };
      }
    }
  }

  /// <summary>
  /// The place of each minnex item for a person's Places: the town of the photo's shown place (id and label), else the
  /// place's own id and name when no town is above it. Context-only inferred rows are omitted.
  /// </summary>
  private static IReadOnlyDictionary<int, (string Id, string Name)> PlaceNames(SqliteConnection connection, PeopleGeneration generation, IReadOnlyList<int> items)
  {
    var placeOfItem = new Dictionary<int, string>();
    foreach (var chunk in items.Chunk(20_000))
    {
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT minnex_item_id, place_id FROM item_places WHERE minnex_item_id IN (SELECT value FROM json_each($ids)) AND place_id IS NOT NULL AND context_only = 0;";
      command.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(chunk.Select(generation.ItemId).ToArray()));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        if (generation.ItemOrdinal(reader.GetString(0)) is var item and >= 0)
        {
          placeOfItem[item] = reader.GetString(1);
        }
      }
    }

    if (placeOfItem.Count == 0)
    {
      return new Dictionary<int, (string, string)>();
    }

    var tree = PlaceTree.Load(connection, placeOfItem.Values.Distinct(StringComparer.Ordinal).ToArray());
    var names = new Dictionary<int, (string Id, string Name)>(placeOfItem.Count);
    foreach (var (item, placeId) in placeOfItem)
    {
      if (tree.Find(placeId) is { } place)
      {
        var town = tree.TownOf(place);
        names[item] = (town?.Id ?? place.Id, town?.Label ?? place.Name);
      }
    }

    return names;
  }

  /// <summary>
  /// <c>people.list</c> with <c>kind=animal</c>: the pets, each in the person shape with its kind, species, owners,
  /// portrait, photo count and years, favourites first and then by name.
  /// </summary>
  public JsonObject ListPets(int offset, int limit, CancellationToken cancellationToken = default)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var registry = PeopleRegistry.Read(connection);
    cancellationToken.ThrowIfCancellationRequested();
    return people.Read(generation =>
    {
      var view = Views(generation);
      var graph = registry.Graph(generation);
      var me = generation.PersonOrdinal(registry.Me);
      var names = ShortNamesOf(generation, view);
      var pets = Enumerable.Range(0, generation.Persons.Count)
          .Where(person => generation.Person(person) is { IsPet: true, Exists: true })
          .OrderByDescending(person => generation.Person(person)!.Favourite)
          .ThenBy(person => generation.Person(person)!.Name ?? string.Empty, StringComparer.CurrentCultureIgnoreCase)
          .ThenBy(person => generation.PersonId(person), StringComparer.Ordinal)
          .ToList();
      var page = new JsonArray();
      foreach (var person in pets.Skip(offset).Take(limit))
      {
        var json = PersonJson(generation, view, registry, graph, person, me, names);
        AddKind(connection, generation, json, person, names);
        page.Add(json);
      }

      return new JsonObject
      {
        ["version"] = generation.Version,
        ["kind"] = "animal",
        ["people"] = page,
        ["page"] = new JsonObject { ["offset"] = offset, ["limit"] = limit, ["total"] = pets.Count },
      };
    });
  }

  /// <summary>Where a band's tiles start in a person's faces, and how many it holds: the bands follow each other.</summary>
  private static (int Start, int Count) BandSlice(PersonFaceList list, string band)
  {
    var start = 0;
    foreach (var key in new[] { "look", "maybe", "auto", "sure" })
    {
      if (key == band)
      {
        return (start, list.Bands[key]);
      }

      start += list.Bands[key];
    }

    return (0, 0);
  }

  private static JsonObject BandsJson(PersonFaceList list) => new()
  {
    ["look"] = list.Bands["look"],
    ["maybe"] = list.Bands["maybe"],
    ["auto"] = list.Bands["auto"],
    ["sure"] = list.Bands["sure"],
  };

  /// <summary>The tiles from <paramref name="start"/>, <paramref name="count"/> of them, weakest first.</summary>
  private static JsonArray FaceTilesJson(PeopleGeneration generation, int person, PersonFaceList list, int start, int count) =>
      FaceTilesJson(generation, person, list, start, count, 0, count, strongestFirst: false);

  /// <summary>
  /// A page of a band that starts at <paramref name="bandStart"/> and holds <paramref name="bandCount"/> tiles: its
  /// <paramref name="limit"/> tiles after <paramref name="offset"/>, counted from the strong end of the band when
  /// <paramref name="strongestFirst"/> is set (the list itself runs from the weakest).
  /// </summary>
  private static JsonArray FaceTilesJson(PeopleGeneration generation, int person, PersonFaceList list, int bandStart, int bandCount, int offset, int limit, bool strongestFirst)
  {
    var session = generation.Session;
    var page = new JsonArray();
    var portrait = generation.Person(person)?.PortraitFaceId;
    var take = Math.Max(0, Math.Min(limit, bandCount - offset));
    for (var step = 0; step < take; step++)
    {
      var at = strongestFirst ? bandStart + bandCount - 1 - offset - step : bandStart + offset + step;
      if (at >= list.Tiles.Count)
      {
        continue;
      }

      var (tile, fit) = list.Tiles[at];
      var json = TileJson(generation, tile);
      json["likeness"] = Round(fit.Likeness);
      json["band"] = PeopleWrites.BandKey(fit.Band);
      json["by"] = OwnerBy(session.OwnerSource[tile[0]]);
      json["namedFrom"] = generation.NamedFrom(session.Faces.Item[tile[0]], session.OwnerSource[tile[0]]);
      json["looksLike"] = fit.OtherPerson >= 0 ? new JsonObject { ["personId"] = generation.PersonId(fit.OtherPerson), ["likeness"] = Round(fit.OtherLikeness) } : null;
      json["isPortrait"] = portrait is not null && tile.Any(row => generation.FaceIds[row] == portrait);
      if (AgeCheckJson(fit.AgeCheck) is { } ageCheck)
      {
        json["ageCheck"] = ageCheck;
      }

      page.Add(json);
    }

    return page;
  }

  /// <summary>The faces set aside, as tiles: those the user does not know, and those set aside for looking like them.</summary>
  private sealed record SetAsideTiles(List<int[]> Mine, List<int[]> Alike);

  /// <summary>
  /// <c>people.setAside</c>: the faces nobody should be asked about again: those the user answered "I don't
  /// know them" (kind <c>you</c>), and those set aside because they look like a face the user does not know
  /// (kind <c>lookAlikes</c>), newest answer first, a page at a time, with both counts.
  /// </summary>
  public JsonObject SetAside(string kind, int offset, int limit) => people.Read(generation =>
  {
    var view = Views(generation);
    var session = generation.Session;
    var all = view.Remember("setAside", () =>
    {
      var mine = new List<int>();
      var alike = new List<int>();
      for (var row = 0; row < session.Owner.Length; row++)
      {
        if (session.Owner[row] >= 0 || view.IsVeiledFor(generation, session.Faces.Item[row], -1))
        {
          continue;
        }

        if (session.Intents.Answer[row] == FaceAnswer.SetAside)
        {
          mine.Add(row);
        }
        else if (session.IsLookAlikeSetAside(row))
        {
          alike.Add(row);
        }
      }

      return new SetAsideTiles(Tiles(generation, mine), Tiles(generation, alike));
    });
    var tiles = kind == "lookAlikes" ? all.Alike : all.Mine;
    var page = new JsonArray();
    foreach (var tile in tiles.Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, MaxPageSize)))
    {
      var json = TileJson(generation, tile);
      json["setAside"] = kind == "lookAlikes" ? "lookAlike" : "you";
      page.Add(json);
    }

    return new JsonObject
    {
      ["version"] = generation.Version,
      ["counts"] = new JsonObject { ["you"] = all.Mine.Count, ["lookAlikes"] = all.Alike.Count },
      ["tiles"] = page,
      ["page"] = new JsonObject { ["offset"] = Math.Max(0, offset), ["limit"] = Math.Clamp(limit, 1, MaxPageSize), ["total"] = tiles.Count },
    };
  });

  /// <summary>
  /// <c>people.suggestions</c>: the faces that may be the person ("Is this Anna?"): faces suggested
  /// one by one, strongest first, then the faces of unknown groups that are clearly them; never in a
  /// minnex item where they already have a face. Returns a bounded page of up to <see cref="MaxSuggestionTiles"/>
  /// tiles with full runner-up likeness measurement on every emitted tile.
  /// </summary>
  public JsonObject? Suggestions(string personId, CancellationToken cancellationToken = default) =>
      Suggestions(personId, 0, MaxSuggestionTiles, cancellationToken);

  public JsonObject? Suggestions(string personId, int offset, int limit, CancellationToken cancellationToken = default) => people.Read(generation =>
  {
    var person = generation.PersonOrdinal(personId);
    if (person < 0)
    {
      return null;
    }

    cancellationToken.ThrowIfCancellationRequested();
    var view = Views(generation);
    var session = generation.Session;
    var faces = SuggestedFaces(generation, view, person);
    var tiles = Tiles(generation, faces);
    var page = new JsonArray();
    if (tiles.Count > 0)
    {
      session.Averages.Settle();
    }

    var namedOnFaces = new bool[generation.Persons.Count];
    for (var p = 0; p < namedOnFaces.Length; p++)
    {
      namedOnFaces[p] = IsNamedOnFaces(generation, p);
    }

    var unit = tiles.Count > 0 ? new float[FaceEmbeddingMatrix.Dimensions] : [];
    // Rank every tile in O(1) first using own-person likeness + kNN score, then bound runner-up checks to the emitted page.
    var ranked = new List<(int[] Tile, float Likeness, double Confidence, float Knn)>(tiles.Count);
    foreach (var tile in tiles)
    {
      var row = tile[0];
      var ownLikeness = MeasureOwnLikeness(session, row, person, unit);
      var knn = session.SuggestionPerson[row] == person ? session.SuggestionScore[row] : -1f;
      var confidence = knn >= 0f ? (ownLikeness * 0.6) + (knn * 0.4) : ownLikeness;
      ranked.Add((tile, ownLikeness, confidence, knn));
    }

    ranked.Sort((a, b) =>
    {
      var order = b.Confidence.CompareTo(a.Confidence);
      if (order != 0)
      {
        return order;
      }

      var likenessOrder = b.Likeness.CompareTo(a.Likeness);
      if (likenessOrder != 0)
      {
        return likenessOrder;
      }

      var knnOrder = b.Knn.CompareTo(a.Knn);
      return knnOrder != 0 ? knnOrder : a.Tile[0].CompareTo(b.Tile[0]);
    });

    var safeOffset = Math.Max(0, offset);
    var safeLimit = Math.Clamp(limit, 1, MaxSuggestionTiles);
    var start = Math.Min(safeOffset, ranked.Count);
    var end = Math.Min(start + safeLimit, ranked.Count);
    bool IsCandidate(int candidate) => candidate >= 0 && candidate < namedOnFaces.Length && namedOnFaces[candidate];
    for (var i = start; i < end; i++)
    {
      if (((i - start) & 63) == 63)
      {
        cancellationToken.ThrowIfCancellationRequested();
      }

      var (tile, ownLikeness, _, _) = ranked[i];
      var json = TileJson(generation, tile);
      var row = tile[0];
      if (session.SetOf(row).IsPerson)
      {
        session.Faces.Embeddings.CopyUnit(row, unit);
      }

      var bestOther = FindSuggestedRunnerUp(generation, row, person, IsCandidate, unit);
      var match = new ReviewTileMatch(ownLikeness, bestOther.Person, bestOther.Likeness);
      var isSuggestion = session.SuggestionPerson[row] == person;
      var hasLikeness = session.Averages.HasAverage(person) || !session.SetOf(row).IsPerson || isSuggestion;
      json["source"] = isSuggestion ? "suggestion" : "group";
      json["score"] = isSuggestion ? Round(session.SuggestionScore[row]) : null;
      json["likeness"] = hasLikeness ? Round(match.Likeness) : null;
      json["highConfidence"] = IsHighConfidenceSuggestion(session, row, person, match);
      json["looksLike"] = match.RunnerUpPerson >= 0 && match.RunnerUpLikeness >= SuggestedRunnerUpMinimumLikeness
          ? new JsonObject { ["personId"] = generation.PersonId(match.RunnerUpPerson), ["likeness"] = Round(match.RunnerUpLikeness) }
          : null;
      page.Add(json);
    }

    return new JsonObject
    {
      ["personId"] = generation.PersonId(person),
      ["version"] = generation.Version,
      ["faceCount"] = faces.Count,
      ["tileCount"] = tiles.Count,
      ["page"] = new JsonObject
      {
        ["offset"] = safeOffset,
        ["limit"] = safeLimit,
        ["total"] = ranked.Count,
      },
      ["tiles"] = page,
    };
  });

  private const float SuggestedRunnerUpMinimumLikeness = 0.35f;

  /// <summary>Maximum suggestion tiles materialized per <c>people.suggestions</c> page so payloads and runner-up measurement stay bounded.</summary>
  public const int MaxSuggestionTiles = 200;

  private static float MeasureOwnLikeness(FaceLearningSession session, int row, int person, float[] unit)
  {
    if (session.SetOf(row).IsPerson)
    {
      if (session.Averages.HasAverage(person))
      {
        session.Faces.Embeddings.CopyUnit(row, unit);
        return TensorPrimitives.Dot(unit, session.Averages.Average(person));
      }

      if (session.SuggestionPerson[row] == person)
      {
        return session.SuggestionScore[row];
      }

      return Math.Max(0f, session.TopThreeMean(row, other => session.Owner[other] == person));
    }

    var faceSet = session.Faces.SetOf(row);
    var ownNearest = session.SuggestionPerson[row] == person
        ? session.SuggestionScore[row]
        : session.TopThreeMean(row, other => session.Owner[other] == person && session.Faces.SetOf(other) == faceSet);
    if (ownNearest >= 0f)
    {
      return ownNearest;
    }

    if (session.Averages.HasAverage(person))
    {
      session.Faces.Embeddings.CopyUnit(row, unit);
      return TensorPrimitives.Dot(unit, session.Averages.Average(person));
    }

    return 0f;
  }

  private static bool IsHighConfidenceSuggestion(FaceLearningSession session, int row, int person, ReviewTileMatch match)
  {
    if (!session.SetOf(row).IsPerson)
    {
      return true;
    }

    var marginOk = match.RunnerUpPerson < 0 || (match.Likeness >= match.RunnerUpLikeness && match.Likeness - match.RunnerUpLikeness >= FaceLearningSession.SuggestionMargin);
    if (!marginOk)
    {
      return false;
    }

    if (match.Likeness >= PersonFaceReview.GroupOwnerLikeness)
    {
      return true;
    }

    return session.SuggestionPerson[row] == person
        && session.SuggestionScore[row] >= FaceLearningSession.EscapeHatchMinimumKnn
        && match.Likeness >= FaceLearningSession.EscapeHatchMinimumAverageLikeness;
  }

  private static (int Person, float Likeness) FindSuggestedRunnerUp(
      PeopleGeneration generation,
      int row,
      int person,
      Func<int, bool> isNamedCandidate,
      float[] unit)
  {
    var session = generation.Session;
    if (session.SetOf(row).IsPerson)
    {
      var best = session.Averages.Likeness(
          unit,
          candidate => candidate != person && isNamedCandidate(candidate) && !session.Intents.IsRejected(row, candidate),
          session.Faces.SetOf(row));
      return (best.Person, best.Person >= 0 ? best.Likeness : 0f);
    }

    var scores = session.PersonScores(row);
    if (scores.Best >= 0 && scores.Best != person && isNamedCandidate(scores.Best) && !session.Intents.IsRejected(row, scores.Best))
    {
      return (scores.Best, scores.BestScore);
    }

    if (scores.Second >= 0 && scores.Second != person && isNamedCandidate(scores.Second) && !session.Intents.IsRejected(row, scores.Second))
    {
      return (scores.Second, scores.SecondScore);
    }

    return (-1, 0f);
  }

  public const int MinReviewBatchFaces = 4;
  public const int DefaultReviewBatchFaces = 24;
  public const int MaxReviewBatchFaces = 48;
  public const int MaxSkippedBatchKeys = 500;
  private const double ContestedRunnerUpFloor = 0.30;
  private const double ClearRunnerUpMargin = 0.12;
  private const double ContestedMarginPenaltyScale = 1.25;

  private readonly record struct ReviewTileMatch(float Likeness, int RunnerUpPerson, float RunnerUpLikeness);

  private static ReviewTileMatch[] ReviewTileMatchesOf(
      PeopleGeneration generation,
      PeopleViews view,
      int person,
      bool[] namedOnFaces,
      IReadOnlyList<int[]> tiles) =>
      view.Remember(string.Create(CultureInfo.InvariantCulture, $"review-matches:{person}"), () =>
      {
        var count = Math.Min(MaxReviewBatchFaces, tiles.Count);
        if (count == 0)
        {
          return [];
        }

        generation.Session.Averages.Settle();
        var buffer = new float[FaceEmbeddingMatrix.Dimensions];
        var measured = new ReviewTileMatch[count];
        for (var i = 0; i < count; i++)
        {
          measured[i] = MeasureReviewTile(generation, tiles[i][0], person, namedOnFaces, buffer);
        }

        return measured;
      });

  private static ReviewTileMatch MeasureReviewTile(
      PeopleGeneration generation,
      int row,
      int person,
      bool[] namedOnFaces,
      float[] unit)
  {
    var session = generation.Session;
    bool IsCandidate(int candidate) => candidate >= 0 && candidate < namedOnFaces.Length && namedOnFaces[candidate];
    if (session.SetOf(row).IsPerson)
    {
      session.Faces.Embeddings.CopyUnit(row, unit);
      float likeness;
      if (session.Averages.HasAverage(person))
      {
        likeness = TensorPrimitives.Dot(unit, session.Averages.Average(person));
      }
      else if (session.SuggestionPerson[row] == person)
      {
        likeness = session.SuggestionScore[row];
      }
      else
      {
        likeness = Math.Max(0f, session.TopThreeMean(row, other => session.Owner[other] == person));
      }

      var bestOther = FindSuggestedRunnerUp(generation, row, person, IsCandidate, unit);
      return new ReviewTileMatch(likeness, bestOther.Person, bestOther.Likeness);
    }

    var faceSet = session.Faces.SetOf(row);
    var ownNearest = session.SuggestionPerson[row] == person
        ? session.SuggestionScore[row]
        : session.TopThreeMean(row, other => session.Owner[other] == person && session.Faces.SetOf(other) == faceSet);
    float animalLikeness;
    if (ownNearest >= 0f)
    {
      animalLikeness = ownNearest;
    }
    else if (session.Averages.HasAverage(person))
    {
      session.Faces.Embeddings.CopyUnit(row, unit);
      animalLikeness = TensorPrimitives.Dot(unit, session.Averages.Average(person));
    }
    else
    {
      animalLikeness = 0f;
    }

    var animalRunnerUp = FindSuggestedRunnerUp(generation, row, person, IsCandidate, unit);
    return new ReviewTileMatch(animalLikeness, animalRunnerUp.Person, animalRunnerUp.Likeness);
  }

  private static double ReviewTileConfidenceWeight(ReviewTileMatch match)
  {
    var own = (double)match.Likeness;
    var contestedPenalty = match.RunnerUpPerson >= 0 && match.RunnerUpLikeness >= ContestedRunnerUpFloor
        ? Math.Max(0.0, ClearRunnerUpMargin - (own - match.RunnerUpLikeness)) * ContestedMarginPenaltyScale
        : 0.0;
    var netSimilarity = Math.Clamp(own - contestedPenalty, 0.0, 1.0);
    var normalized = Math.Clamp((netSimilarity - 0.30) / 0.50, 0.0, 1.25);
    return 0.04 + (3.20 * Math.Pow(normalized, 2.4));
  }

  private sealed record ReviewGroupPurity(double Value);

  /// <summary>
  /// Computes a purity multiplier for an unnamed review cluster in O(m) using the exact mean pairwise cosine
  /// similarity across its unit embeddings: <c>(||sum||² - m) / (m * (m - 1))</c>, adjusted for the fraction of
  /// weakly-linked faces. Cohesive single-person clusters stay near 1.0; noisy mixed-identity clusters drop steeply.
  /// </summary>
  private static double ReviewGroupPurityOf(PeopleGeneration generation, PeopleViews view, UnknownGroupListing listing) =>
      view.Remember(string.Create(CultureInfo.InvariantCulture, $"review-purity:{listing.Group.Key}"), () =>
      {
        var session = generation.Session;
        var order = listing.ReviewOrder;
        var count = Math.Min(MaxReviewBatchFaces, order.Length);
        if (count < 2)
        {
          return new ReviewGroupPurity(1.0);
        }

        var dim = session.SetOf(order[0]).IsPerson ? FaceEmbeddingMatrix.Dimensions : FaceLearningSet.AnimalDimensions;
        var sum = new float[dim];
        var unit = new float[FaceEmbeddingMatrix.Dimensions];
        var weakCount = 0;
        var sampled = 0;
        for (var i = 0; i < count; i++)
        {
          var row = order[i];
          session.Faces.Embeddings.CopyUnit(row, unit);
          for (var d = 0; d < dim; d++)
          {
            sum[d] += unit[d];
          }

          if (i < listing.WeakInOrder.Length && listing.WeakInOrder[i])
          {
            weakCount++;
          }

          sampled++;
        }

        if (sampled < 2)
        {
          return new ReviewGroupPurity(1.0);
        }

        double sumNormSq = 0;
        for (var d = 0; d < dim; d++)
        {
          sumNormSq += sum[d] * (double)sum[d];
        }

        var meanPairwise = Math.Clamp((sumNormSq - sampled) / (sampled * (double)(sampled - 1)), -1.0, 1.0);
        double cohesion;
        if (meanPairwise >= 0.68)
        {
          cohesion = 1.0 + Math.Min(0.08, (meanPairwise - 0.68) * 0.25);
        }
        else if (meanPairwise >= 0.45)
        {
          var t = (meanPairwise - 0.45) / (0.68 - 0.45);
          cohesion = 0.25 + (0.75 * t * t);
        }
        else
        {
          cohesion = 0.12 + (0.13 * Math.Clamp(meanPairwise / 0.45, 0.0, 1.0));
        }

        var weakRatio = weakCount / (double)sampled;
        var weakPenalty = 1.0 - (0.30 * Math.Clamp(weakRatio, 0.0, 1.0));
        return new ReviewGroupPurity(Math.Clamp(cohesion * weakPenalty, 0.08, 1.08));
      }).Value;

  private static double ReviewGroupRecencyFactor(int? lastYear, int referenceYear)
  {
    if (lastYear is not { } year)
    {
      return 0.78;
    }

    var age = Math.Max(0, referenceYear - year);
    return age switch
    {
      <= 1 => 1.15,
      <= 4 => 1.00,
      <= 9 => 0.85,
      _ => 0.70,
    };
  }

  /// <summary>
  /// <c>people.nextReviewBatch</c>: picks the single highest-utility review batch across named people/pets with
  /// suggested faces and recurring unnamed clusters, capped to <paramref name="maxFaces"/> so every face fits the
  /// modal viewport at once. Reflects every answer in memory immediately.
  /// </summary>
  public JsonObject? NextReviewBatch(
      int maxFaces = DefaultReviewBatchFaces,
      string? personId = null,
      IReadOnlyCollection<string>? skippedKeys = null,
      CancellationToken cancellationToken = default,
      string? groupId = null)
  {
    var limit = Math.Clamp(maxFaces, MinReviewBatchFaces, MaxReviewBatchFaces);
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var registry = PeopleRegistry.Read(connection);
    return people.Read(generation =>
    {
      cancellationToken.ThrowIfCancellationRequested();
      var view = Views(generation);
      var session = generation.Session;
      var shortNames = ShortNamesOf(generation, view);
      var suggestedIndex = Sidecar.SuggestedFaces.Of(generation, view);
      var skipped = skippedKeys is { Count: > 0 } ? new HashSet<string>(skippedKeys, StringComparer.Ordinal) : null;

      session.Averages.Settle();

      var namedOnFaces = new bool[generation.Persons.Count];
      for (var p = 0; p < namedOnFaces.Length; p++)
      {
        namedOnFaces[p] = IsNamedOnFaces(generation, p);
      }

      UnknownGroupListing? scopedListing = null;
      int? scopedPerson = null;
      if (groupId is not null)
      {
        if (!generation.RowOfFace.TryGetValue(groupId, out var groupFaceRow))
        {
          return null;
        }

        if ((view.ListingByKey.GetValueOrDefault(groupFaceRow) ?? view.ListingOfFace(groupFaceRow)) is { } foundListing)
        {
          scopedListing = foundListing;
        }
        else if (session.IsFree(groupFaceRow) && VisibleFaces(generation, view, [groupFaceRow]).Count > 0)
        {
          // After answering an earlier viewport page of a cluster, the remaining free face can lose its 2+-face
          // UnknownFaceGroup listing (either as a 1-face remainder or because Relearn matched it to a named person).
          // Keep groupId strictly scoped to that remainder face as an unnamed batch (with candidate scoring surfacing
          // any newly named match) rather than pulling unrelated global suggestions from another person's queue.
          scopedListing = UnknownGroupListing.Describe(session, new UnknownFaceGroup([groupFaceRow], [false]));
        }
        else
        {
          return null;
        }
      }
      else if (personId is not null)
      {
        var resolved = generation.PersonOrdinal(personId);
        if (resolved < 0)
        {
          return null;
        }

        scopedPerson = resolved;
      }

      // Track registered family tree members, immediate family linked to "me", and circle members for priority weighting.
      var familyLinked = new HashSet<string>(StringComparer.Ordinal);
      var immediateFamily = new HashSet<string>(StringComparer.Ordinal);
      var hasMe = !string.IsNullOrEmpty(registry.Me);
      if (hasMe)
      {
        immediateFamily.Add(registry.Me!);
      }

      foreach (var link in registry.Links)
      {
        familyLinked.Add(link.A);
        familyLinked.Add(link.B);
        if (hasMe && link.A == registry.Me)
        {
          immediateFamily.Add(link.B);
        }
        else if (hasMe && link.B == registry.Me)
        {
          immediateFamily.Add(link.A);
        }
      }

      var inCircle = new HashSet<string>(StringComparer.Ordinal);
      foreach (var (id, circles) in registry.Circles)
      {
        if (circles.Count > 0)
        {
          inCircle.Add(id);
        }
      }

      var closeOrdinals = new HashSet<int>();
      for (var p = 0; p < namedOnFaces.Length; p++)
      {
        if (!namedOnFaces[p] || generation.Person(p) is not { } rec)
        {
          continue;
        }

        if (rec.Favourite || immediateFamily.Contains(rec.Id) || familyLinked.Contains(rec.Id) || inCircle.Contains(rec.Id))
        {
          closeOrdinals.Add(p);
        }
      }

      var remainingBatches = 0;
      var remainingFaces = 0;
      double bestScore = double.NegativeInfinity;
      string? bestKey = null;
      int bestPerson = -1;
      ReviewTileMatch[]? bestMatches = null;
      UnknownGroupListing? bestListing = null;

      if (scopedListing is not null)
      {
        var resolvedGroupId = generation.FaceIds[scopedListing.Group.Key];
        var key = $"group:{resolvedGroupId}";
        if (skipped?.Contains(key) != true)
        {
          remainingBatches = 1;
          remainingFaces = Math.Max(1, scopedListing.Items);
          bestKey = key;
          bestListing = scopedListing;
        }
      }
      else
      {
        IEnumerable<int> namedPool = scopedPerson is { } only
            ? (suggestedIndex.For(only).TileCount > 0 ? [only] : [])
            : suggestedIndex.Persons.Where(person => person < namedOnFaces.Length && namedOnFaces[person] && suggestedIndex.For(person).TileCount > 0);

        foreach (var person in namedPool)
        {
          cancellationToken.ThrowIfCancellationRequested();
          var record = generation.Person(person);
          if (record is null)
          {
            continue;
          }

          var key = $"person:{record.Id}";
          if (skipped?.Contains(key) == true)
          {
            continue;
          }

          var entry = suggestedIndex.For(person);
          if (entry.TileCount <= 0)
          {
            continue;
          }

          remainingBatches++;
          remainingFaces += entry.TileCount;

          var matches = ReviewTileMatchesOf(generation, view, person, namedOnFaces, entry.Tiles);
          var batchCount = Math.Min(limit, matches.Length);
          double weightSum = 0;
          for (var i = 0; i < batchCount; i++)
          {
            weightSum += ReviewTileConfidenceWeight(matches[i]);
          }

          var batchConfidence = batchCount > 0 ? weightSum / batchCount : 0.04;
          var refCount = session.Averages.ReferenceCount(person);
          var refBoost = refCount < 30 ? 0.12 * (1.0 - (refCount / 30.0)) : 0.0;
          var photoCount = person < view.PhotoCounts.Length ? view.PhotoCounts[person] : 0;
          var isMe = hasMe && record.Id == registry.Me;
          var isImmediateFamily = immediateFamily.Contains(record.Id);
          var isLinkedFamily = familyLinked.Contains(record.Id);
          var isInCircle = inCircle.Contains(record.Id);
          var prominence = (isMe ? 0.18 : 0.0)
              + (isImmediateFamily && !isMe ? 0.35 : 0.0)
              + (isLinkedFamily && !isImmediateFamily ? 0.22 : 0.0)
              + (record.Favourite ? 0.14 : 0.0)
              + (isInCircle ? 0.08 : 0.0)
              + Math.Min(0.28, Math.Log10(1.0 + photoCount) * 0.07);
          var utility = Math.Log2(1.0 + batchCount) * batchConfidence * (1.0 + prominence + refBoost);

          if (utility > bestScore || (utility == bestScore && string.CompareOrdinal(key, bestKey) < 0))
          {
            bestScore = utility;
            bestKey = key;
            bestPerson = person;
            bestMatches = matches;
            bestListing = null;
          }
        }

        if (scopedPerson is null)
        {
          var toName = ToName(generation, view);
          var referenceYear = toName.Select(l => l.LastYear).Where(y => y.HasValue).Select(y => y!.Value).DefaultIfEmpty(DateTime.UtcNow.Year).Max();
          foreach (var listing in toName)
          {
            cancellationToken.ThrowIfCancellationRequested();
            if (!listing.Recurring)
            {
              continue;
            }

            var listingGroupId = generation.FaceIds[listing.Group.Key];
            var key = $"group:{listingGroupId}";
            if (skipped?.Contains(key) == true)
            {
              continue;
            }

            var tileEstimate = Math.Max(1, listing.Items);
            remainingBatches++;
            remainingFaces += tileEstimate;

            var dayScore = Math.Log2(1.0 + listing.Days) * 0.90;
            var itemScore = Math.Log2(1.0 + listing.Items) * 0.55;
            var coOccurClose = listing.OftenWith.Any(closeOrdinals.Contains);
            var coOccurNamed = listing.OftenWith.Any(p => p < namedOnFaces.Length && namedOnFaces[p]);
            var coOccur = coOccurClose ? 0.45 : (coOccurNamed ? 0.20 : 0.0);
            var taggedClose = listing.Tagged.Any(t => closeOrdinals.Contains(t.Person));
            var taggedNamed = listing.Tagged.Any(t => t.Person < namedOnFaces.Length && namedOnFaces[t.Person]);
            var tagged = taggedClose ? 0.50 : (taggedNamed ? 0.25 : 0.0);
            var leadRatio = listing.LeadCount > 0 ? Math.Min(1.0, listing.LeadCount / (double)limit) : 0.25;
            var purity = ReviewGroupPurityOf(generation, view, listing);
            var recency = ReviewGroupRecencyFactor(listing.LastYear, referenceYear);
            var utility = (dayScore + itemScore) * (1.0 + coOccur + tagged) * (0.70 + (0.30 * leadRatio)) * purity * recency;

            if (utility > bestScore || (utility == bestScore && string.CompareOrdinal(key, bestKey) < 0))
            {
              bestScore = utility;
              bestKey = key;
              bestPerson = -1;
              bestMatches = null;
              bestListing = listing;
            }
          }
        }
      }

      if (bestKey is null)
      {
        return new JsonObject
        {
          ["kind"] = "empty",
          ["version"] = generation.Version,
          ["batchKey"] = null,
          ["remainingBatches"] = 0,
          ["remainingFaces"] = 0,
        };
      }

      if (bestPerson >= 0)
      {
        var record = generation.Person(bestPerson)!;
        var allTiles = suggestedIndex.For(bestPerson).Tiles;
        var matches = bestMatches ?? ReviewTileMatchesOf(generation, view, bestPerson, namedOnFaces, allTiles);
        var batchCount = Math.Min(limit, Math.Min(allTiles.Count, matches.Length));
        var page = new JsonArray();
        for (var i = 0; i < batchCount; i++)
        {
          var tile = allTiles[i];
          var json = TileJson(generation, tile);
          var row = tile[0];
          var match = matches[i];
          json["source"] = session.SuggestionPerson[row] == bestPerson ? "suggestion" : "group";
          json["likeness"] = Round(match.Likeness);
          json["highConfidence"] = IsHighConfidenceSuggestion(session, row, bestPerson, match);
          JsonObject? runnerUp = null;
          if (match.RunnerUpPerson >= 0 && match.RunnerUpLikeness >= SuggestedRunnerUpMinimumLikeness)
          {
            var otherId = generation.PersonId(match.RunnerUpPerson)!;
            var otherRec = generation.Person(match.RunnerUpPerson);
            runnerUp = new JsonObject
            {
              ["personId"] = otherId,
              ["likeness"] = Round(match.RunnerUpLikeness),
              ["name"] = otherRec?.Name ?? otherId,
              ["shortName"] = shortNames.GetValueOrDefault(match.RunnerUpPerson) ?? otherRec?.Name ?? otherId,
            };
          }

          json["looksLike"] = runnerUp;
          page.Add(json);
        }

        var portrait = view.Portraits.TryGetValue(bestPerson, out var chosenPortrait) && !chosenPortrait.IsPhoto && chosenPortrait.Face >= 0
            ? new JsonObject { ["faceId"] = generation.FaceIds[chosenPortrait.Face] }
            : null;
        var photoCount = bestPerson < view.PhotoCounts.Length ? view.PhotoCounts[bestPerson] : 0;
        return new JsonObject
        {
          ["kind"] = "named",
          ["version"] = generation.Version,
          ["batchKey"] = bestKey,
          ["remainingBatches"] = remainingBatches,
          ["remainingFaces"] = remainingFaces,
          ["totalSuggestedForPerson"] = allTiles.Count,
          ["person"] = new JsonObject
          {
            ["id"] = record.Id,
            ["kind"] = record.IsPet ? "animal" : "person",
            ["species"] = record.Species,
            ["name"] = record.Name,
            ["shortName"] = shortNames.GetValueOrDefault(bestPerson) ?? record.Name,
            ["portrait"] = portrait,
            ["photoCount"] = photoCount,
            ["referenceCount"] = session.Averages.ReferenceCount(bestPerson),
          },
          ["tiles"] = page,
        };
      }

      // Unnamed recurring cluster won (or an explicit groupId was requested).
      var listingWin = bestListing!;
      var groupJson = GroupJson(generation, view, listingWin, 0, limit, new HashSet<int>());
      if (groupJson["tiles"] is not JsonArray winTiles || winTiles.Count == 0)
      {
        return new JsonObject
        {
          ["kind"] = "empty",
          ["version"] = generation.Version,
          ["batchKey"] = null,
          ["remainingBatches"] = 0,
          ["remainingFaces"] = 0,
        };
      }

      var visible = VisibleFaces(generation, view, listingWin.ReviewOrder).Take(CandidateFaces).ToList();
      var rankedCandidates = NameCandidates.For(session, visible, Context(generation, view, registry, null, null)).ToList();
      var sheetOwner = SheetOwner(generation, view, listingWin);
      if (sheetOwner is { } owner)
      {
        var at = rankedCandidates.FindIndex(candidate => candidate.Person == owner.Person);
        var first = at >= 0 ? rankedCandidates[at] : new NameCandidate(owner.Person, owner.Likeness, owner.Likeness, [new NameCandidateReason(NameCandidateReasonKind.LooksAlike)]);
        if (at >= 0)
        {
          rankedCandidates.RemoveAt(at);
        }

        rankedCandidates.Insert(0, first);
      }

      var items = visible.Select(face => session.Faces.Item[face]).Distinct().ToArray();
      JsonArray? PhotosWith(NameCandidate candidate) => candidate.Reasons.Any(reason => reason.Kind == NameCandidateReasonKind.Together)
          ? new JsonArray(items.Where(item => session.IsFaced(item, candidate.Person)).Select(item => (JsonNode)generation.ItemId(item)).ToArray())
          : null;

      var oftenWith = new JsonArray();
      foreach (var p in listingWin.OftenWith)
      {
        if (!IsNamedOnFaces(generation, p) || p == sheetOwner?.Person || generation.Person(p) is not { } rec)
        {
          continue;
        }

        oftenWith.Add(new JsonObject
        {
          ["personId"] = rec.Id,
          ["name"] = rec.Name,
          ["shortName"] = shortNames.GetValueOrDefault(p) ?? rec.Name,
        });
      }

      var taggedArr = new JsonArray();
      foreach (var entry in listingWin.Tagged)
      {
        if (!IsNamedOnFaces(generation, entry.Person) || generation.Person(entry.Person) is not { } rec)
        {
          continue;
        }

        taggedArr.Add(new JsonObject
        {
          ["personId"] = rec.Id,
          ["name"] = rec.Name,
          ["shortName"] = shortNames.GetValueOrDefault(entry.Person) ?? rec.Name,
          ["count"] = entry.Count,
        });
      }

      var tilesArr = winTiles.DeepClone();
      return new JsonObject
      {
        ["kind"] = "unnamed",
        ["version"] = generation.Version,
        ["batchKey"] = bestKey,
        ["remainingBatches"] = remainingBatches,
        ["remainingFaces"] = remainingFaces,
        ["group"] = new JsonObject
        {
          ["groupId"] = groupJson["groupId"]!.GetValue<string>(),
          ["kind"] = groupJson["kind"]!.GetValue<string>(),
          ["species"] = groupJson["species"]?.DeepClone(),
          ["tileCount"] = groupJson["tileCount"]!.GetValue<int>(),
          ["itemCount"] = listingWin.Items,
          ["dayCount"] = listingWin.Days,
          ["firstYear"] = listingWin.FirstYear,
          ["lastYear"] = listingWin.LastYear,
          ["oftenWith"] = oftenWith,
          ["tagged"] = taggedArr,
          ["following"] = groupJson["following"]?.DeepClone(),
          ["clearlyPerson"] = groupJson["clearlyPerson"]?.DeepClone(),
        },
        ["candidates"] = CandidatesJson(generation, rankedCandidates, PhotosWith),
        ["tiles"] = tilesArr,
      };
    });
  }

  /// <summary>
  /// <c>people.unknownGroups</c>: groups of faces not named yet, recurring groups (seen on
  /// <paramref name="minDays"/> days or more) by days then faces, each with its lead faces, days,
  /// years, the persons often with it, tagged persons and its likely person. A group "Is this…?" offers
  /// as someone you named is asked about there, and is not listed.
  /// </summary>
  public JsonObject UnknownGroups(int minDays, int offset, int limit, int faces, string kind = "person") => people.Read(generation =>
  {
    var view = Views(generation);
    var listings = OfKind(generation, ToName(generation, view), kind);
    var selected = listings.Where(listing => listing.Days >= minDays).ToList();
    var groups = new JsonArray();
    foreach (var listing in selected.Skip(offset).Take(limit))
    {
      groups.Add(CardJson(generation, view, listing, faces));
    }

    return new JsonObject
    {
      ["version"] = generation.Version,
      ["recurring"] = listings.Count(listing => listing.Recurring),
      ["oneDay"] = listings.Count(listing => !listing.Recurring),
      ["groups"] = groups,
      ["page"] = new JsonObject { ["offset"] = offset, ["limit"] = limit, ["total"] = selected.Count },
    };
  });

  /// <summary>
  /// The first <paramref name="limit"/> groups <see cref="UnknownGroups"/> lists with at least <paramref name="minDays"/>
  /// and at most <paramref name="maxDays"/> days, in its order, each by its id with a tag that changes whenever its card
  /// with <paramref name="faces"/> lead faces would read otherwise, and a tag of those groups. Given that tag as it still
  /// is (<paramref name="ifTag"/>), only the counts are answered, with <c>same</c>: a page that holds the groups reads
  /// again only the cards that changed. Only the groups answered are worked out, so a page that shows a row of cards
  /// reads a row, however many groups the library has.
  /// </summary>
  public JsonObject UnknownGroupKeys(int minDays, int faces, string? ifTag, int maxDays = int.MaxValue, int limit = int.MaxValue, string kind = "person") => people.Read(generation =>
  {
    var view = Views(generation);
    var listings = OfKind(generation, ToName(generation, view), kind);
    var keys = CardTags(generation, view, listings.Where(listing => listing.Days >= minDays && listing.Days <= maxDays).Take(limit).ToList(), faces);
    var tag = TagOf(string.Join('\n', keys.Select(key => $"{key.GroupId} {key.Tag}")));
    var answer = new JsonObject
    {
      ["version"] = generation.Version,
      ["tag"] = tag,
      ["recurring"] = listings.Count(listing => listing.Recurring),
      ["oneDay"] = listings.Count(listing => !listing.Recurring),
    };
    if (ifTag == tag)
    {
      answer["same"] = true;
    }
    else
    {
      answer["keys"] = new JsonArray(keys.Select(key => (JsonNode)new JsonObject { ["groupId"] = key.GroupId, ["tag"] = key.Tag }).ToArray());
    }

    return answer;
  });

  /// <summary>
  /// The cards of the groups asked for that <see cref="UnknownGroups"/> lists now, in the order asked, each with its tag
  /// as <see cref="UnknownGroupKeys"/> gives it; a group that is not listed now is left out.
  /// </summary>
  public JsonObject UnknownGroupCards(IReadOnlyList<string> groupIds, int faces) => people.Read(generation =>
  {
    var view = Views(generation);
    var listed = ToName(generation, view).Select(listing => listing.Group.Key).ToHashSet();
    var asked = groupIds.Distinct(StringComparer.Ordinal)
        .Select(groupId => generation.RowOfFace.TryGetValue(groupId, out var key) && listed.Contains(key) ? view.ListingByKey[key] : null)
        .OfType<UnknownGroupListing>()
        .ToList();
    var tags = CardTags(generation, view, asked, faces);
    var groups = new JsonArray();
    for (var index = 0; index < asked.Count; index++)
    {
      var card = CardJson(generation, view, asked[index], faces);
      card["tag"] = tags[index].Tag;
      groups.Add(card);
    }

    return new JsonObject { ["version"] = generation.Version, ["groups"] = groups };
  });

  /// <summary>
  /// The groups of one kind: <c>person</c> the groups of people's faces, <c>animal</c> those of cats' and dogs' faces. A
  /// group's faces are of one learning set.
  /// </summary>
  private static List<UnknownGroupListing> OfKind(PeopleGeneration generation, List<UnknownGroupListing> listings, string kind) =>
      listings.Where(listing => (generation.SetOfFace(listing.Group.Key) == FaceSetKind.Person) == (kind != "animal")).ToList();

  /// <summary>
  /// The groups "Who is this?" asks about, in its order: those with a face you can see, less those "Is this…?" offers as
  /// someone you named, which are asked about there.
  /// </summary>
  private static List<UnknownGroupListing> ToName(PeopleGeneration generation, PeopleViews view) =>
      view.Remember("to-name", () =>
      {
        var offered = Sidecar.SuggestedFaces.Of(generation, view);
        return view.VisibleListings.Where(listing => !offered.Offers(listing)).ToList();
      });

  /// <summary>The card of a group in "Who is this?": the group without what only its sheet reads.</summary>
  private JsonObject CardJson(PeopleGeneration generation, PeopleViews view, UnknownGroupListing listing, int faces)
  {
    var card = GroupJson(generation, view, listing, 0, faces);
    card.Remove("following");
    return card;
  }

  /// <summary>
  /// The id and the tag of the card of each group, with <paramref name="faces"/> lead faces, in their order: the tag is
  /// worked out from the card itself, so it changes exactly when the card would read otherwise. The tags are kept with
  /// the views: a card is worked out once for them, and only when a read lists it.
  /// </summary>
  private List<(string GroupId, string Tag)> CardTags(PeopleGeneration generation, PeopleViews view, IReadOnlyList<UnknownGroupListing> listings, int faces)
  {
    var kept = view.Remember(string.Create(CultureInfo.InvariantCulture, $"group-cards:{faces}"), () => new ConcurrentDictionary<int, (string GroupId, string Tag)>());
    Parallel.ForEach(listings.Where(listing => !kept.ContainsKey(listing.Group.Key)), listing =>
        kept[listing.Group.Key] = (generation.FaceIds[listing.Group.Key], TagOf(CardJson(generation, view, listing, faces).ToJsonString())));
    return listings.Select(listing => kept[listing.Group.Key]).ToList();
  }

  /// <summary>A short tag of a text: the same text gives the same tag.</summary>
  private static string TagOf(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 8));

  /// <summary>How many tiles one page of a "Who is this?" sheet holds, unless asked otherwise.</summary>
  public const int GroupPageSize = 120;

  /// <summary>How many of a group's first faces the people it could be are worked out from.</summary>
  public const int CandidateFaces = 300;

  /// <summary>
  /// One unknown group as its "Who is this?" sheet opens it: its faces in review order as tiles, a page at a time
  /// (<c>page.total</c> counts every tile), with the people it could be, worked out from its first faces.
  /// </summary>
  public JsonObject? UnknownGroup(string groupId, int offset = 0, int limit = GroupPageSize, CancellationToken cancellationToken = default)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var registry = PeopleRegistry.Read(connection);
    return people.Read(generation =>
    {
      var view = Views(generation);
      if (!generation.RowOfFace.TryGetValue(groupId, out var key) || (view.ListingByKey.GetValueOrDefault(key) ?? view.ListingOfFace(key)) is not { } listing)
      {
        return null;
      }

      cancellationToken.ThrowIfCancellationRequested();
      var result = GroupJson(generation, view, listing, offset, limit);
      result["page"] = new JsonObject { ["offset"] = offset, ["limit"] = limit, ["total"] = result["tileCount"]!.GetValue<int>() };
      var visible = VisibleFaces(generation, view, listing.ReviewOrder).Take(CandidateFaces).ToList();
      var candidates = NameCandidates.For(generation.Session, visible, Context(generation, view, registry, null, null)).ToList();
      // The sheet says the faces look clearly like their owner, so the owner is always offered, and first; a hidden
      // owner never is. That holds when the owner is named by face in some of these photos too: a name there may be wrong.
      if (SheetOwner(generation, view, listing) is { } owner)
      {
        var at = candidates.FindIndex(candidate => candidate.Person == owner.Person);
        var first = at >= 0 ? candidates[at] : new NameCandidate(owner.Person, owner.Likeness, owner.Likeness, [new NameCandidateReason(NameCandidateReasonKind.LooksAlike)]);
        if (at >= 0)
        {
          candidates.RemoveAt(at);
        }

        candidates.Insert(0, first);
      }

      // Every photo where a candidate is named by face too, the photos the reason counts, so a wrong name there can be
      // put right.
      var items = visible.Select(face => generation.Session.Faces.Item[face]).Distinct().ToArray();
      JsonArray? PhotosWith(NameCandidate candidate) => candidate.Reasons.Any(reason => reason.Kind == NameCandidateReasonKind.Together)
          ? new JsonArray(items.Where(item => generation.Session.IsFaced(item, candidate.Person)).Select(item => (JsonNode)generation.ItemId(item)).ToArray())
          : null;
      result["candidates"] = CandidatesJson(generation, candidates, PhotosWith);
      return result;
    });
  }

  /// <summary>
  /// More faces of an unknown group for its open "Who is this?" sheet: the first tiles, in review order, of those the
  /// sheet has not read yet (<paramref name="seen"/>), each saying whether it is one of the group's lead faces;
  /// <c>page.total</c> counts every tile not read yet. The group is the one holding <paramref name="groupId"/>, or else
  /// one holding a face read before: faces answered meanwhile have left the group and its order, so nothing is skipped
  /// when they do.
  /// </summary>
  public JsonObject? UnknownGroupFaces(string groupId, IReadOnlyCollection<string> seen, int limit) => people.Read(generation =>
  {
    var view = Views(generation);
    var listing = generation.RowOfFace.TryGetValue(groupId, out var key) ? view.ListingOfFace(key) : null;
    var seenSets = new HashSet<int>();
    foreach (var id in seen)
    {
      if (generation.RowOfFace.TryGetValue(id, out var row))
      {
        seenSets.Add(generation.TwinSet.Length > row ? generation.TwinSet[row] : row);
        listing ??= view.ListingOfFace(row);
      }
    }

    if (listing is null)
    {
      return null;
    }

    var result = GroupJson(generation, view, listing, 0, limit, seenSets);
    var tiles = result["tiles"]!;
    var following = result["following"];
    result.Remove("tiles");
    result.Remove("following");
    return new JsonObject
    {
      ["groupId"] = result["groupId"]!.GetValue<string>(),
      ["following"] = following?.GetValue<string>(),
      ["tiles"] = tiles,
      ["page"] = new JsonObject { ["limit"] = limit, ["total"] = result["tileCount"]!.GetValue<int>() },
    };
  });

  /// <summary><c>people.candidates</c>: who a set of faces could be, up to 5 with their reasons; for one face of the photo sheet, its suggested person first.</summary>
  public JsonObject Candidates(IReadOnlyList<string> faceIds, string? aboutPersonId, IReadOnlyList<string>? excludedPersonIds, bool photoFace)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var registry = PeopleRegistry.Read(connection);
    return people.Read(generation =>
    {
      var view = Views(generation);
      var rows = faceIds.Where(generation.RowOfFace.ContainsKey).Select(id => generation.RowOfFace[id]).Distinct().ToList();
      var context = Context(generation, view, registry, aboutPersonId, excludedPersonIds);
      var candidates = photoFace && rows.Count == 1
          ? NameCandidates.ForPhotoFace(generation.Session, rows[0], context)
          : NameCandidates.For(generation.Session, rows, context);
      return new JsonObject
      {
        ["version"] = generation.Version,
        ["faces"] = rows.Count,
        ["candidates"] = CandidatesJson(generation, candidates),
      };
    });
  }

  /// <summary><c>people.likeness</c>: how alike each face is to a selection ("select alike"), never for a face in the photo of a selected face.</summary>
  public JsonObject Likeness(IReadOnlyList<string> selectedIds, IReadOnlyList<string> amongIds) => people.Read(generation =>
  {
    var selected = selectedIds.Where(generation.RowOfFace.ContainsKey).Select(id => generation.RowOfFace[id]).Distinct().ToList();
    var among = amongIds.Where(generation.RowOfFace.ContainsKey).Select(id => generation.RowOfFace[id]).Distinct().ToList();
    var likeness = PersonFaceReview.LikenessToSelection(generation.Session, selected, among);
    return new JsonObject
    {
      ["version"] = generation.Version,
      ["likeness"] = new JsonArray(likeness
          .OrderByDescending(entry => entry.Value)
          .ThenBy(entry => entry.Key)
          .Select(entry => (JsonNode)new JsonObject { ["faceId"] = generation.FaceIds[entry.Key], ["likeness"] = Round(entry.Value) })
          .ToArray()),
    };
  });

  /// <summary>
  /// <c>faces.ofItem</c>: the faces of one minnex item with their boxes, owners, suggestions,
  /// attributes, expression readings and numbers left to right as the picture is shown (after the
  /// user's turn), the faces the user drew, faces that detection no longer finds but an answer names,
  /// the detection's state, and the unnamed faces of 32 px or more in order. Null for an unknown minnex
  /// item or one no longer in the library, and whether the user marked it as a collage. A face is never
  /// suggested as a person the user hid.
  /// </summary>
  public JsonObject? FacesOfItem(string minnexItemId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    if (MinnexItems.ResolveId(connection, minnexItemId) is not { } id || !IsActiveItem(connection, id))
    {
      return null;
    }

    var stored = ReadItemFaces(connection, id);
    var turns = QuarterTurns(connection, id);
    var collage = PeopleInputs.Exists(connection, "SELECT 1 FROM item_collage_intent WHERE minnex_item_id = $id;", ("$id", id));
    return people.Read(generation =>
    {
      var session = generation.Session;
      var faces = new List<(JsonObject Json, double X, bool Unnamed, (double X, double Y, double W, double H) Box)>();
      foreach (var face in stored)
      {
        var json = new JsonObject
        {
          ["faceId"] = face.Id,
          ["kind"] = face.Kind,
          ["species"] = face.Species,
          ["source"] = face.Source,
          ["detected"] = face.State == FaceSchema.StateCurrent,
          ["box"] = Box(face.Box.CenterX, face.Box.CenterY, face.Box.Width, face.Box.Height),
          ["px"] = face.Px,
          ["score"] = face.Score is { } score ? Round(score) : null,
        };
        var owner = face.OwnerPersonId;
        var by = face.OwnerBy;
        var unnamed = false;
        if (generation.RowOfFace.TryGetValue(face.Id, out var row))
        {
          owner = session.Owner[row] >= 0 ? generation.PersonId(session.Owner[row]) : null;
          by = session.Owner[row] >= 0 ? OwnerBy(session.OwnerSource[row]) : null;
          json["suggestion"] = session.Owner[row] < 0 && !session.IsCopyOfOwnedFace(row) && session.SuggestionPerson[row] >= 0 && IsNamedOnFaces(generation, session.SuggestionPerson[row]) ? new JsonObject { ["personId"] = generation.PersonId(session.SuggestionPerson[row]), ["score"] = Round(session.SuggestionScore[row]) } : null;
          json["setAside"] = session.IsLookAlikeSetAside(row) || session.Intents.Answer[row] == FaceAnswer.SetAside;
          json["twins"] = TwinsJson(generation, row);
          unnamed = session.IsFree(row) && (face.Kind == FaceSchema.KindAnimal || session.Faces.Px[row] >= FaceLearningSession.LookAlikeMinimumPx) && session.Intents.Answer[row] != FaceAnswer.Nobody;
        }
        else if (face.Source == FaceSchema.DetectionSourceManual)
        {
          by = owner is null ? null : "user";
        }

        json["owner"] = owner is null ? null : new JsonObject { ["personId"] = owner, ["by"] = by };
        if (owner is not null)
        {
          if (generation.PersonOrdinal(owner) is var ownerOrd and >= 0 && generation.Person(ownerOrd) is { } ownerPerson)
          {
            if (ownerPerson.Born is { } ownerBorn && !string.IsNullOrWhiteSpace(ownerBorn))
            {
              json["owner"]!["born"] = ownerBorn;
            }

            if (ownerPerson.Died is { } ownerDied && !string.IsNullOrWhiteSpace(ownerDied))
            {
              json["owner"]!["died"] = ownerDied;
            }
          }

          if (generation.RowOfFace.TryGetValue(face.Id, out var ownedRow) && generation.NamedFrom(session.Faces.Item[ownedRow], session.OwnerSource[ownedRow]) is { } namedFrom)
          {
            json["owner"]!["namedFrom"] = namedFrom;
          }
        }
        json["answer"] = face.Answer;
        json["attributes"] = face.Attributes;
        json["expression"] = face.Expression;
        var shown = face.Box.TurnClockwise(turns);
        faces.Add((json, shown.CenterX, unnamed && face.State == FaceSchema.StateCurrent, (face.Box.CenterX, face.Box.CenterY, face.Box.Width, face.Box.Height)));
      }

      var ordered = faces.OrderBy(face => face.X).ThenBy(face => face.Json["faceId"]!.GetValue<string>(), StringComparer.Ordinal).ToList();
      var list = new JsonArray();
      for (var index = 0; index < ordered.Count; index++)
      {
        ordered[index].Json["number"] = index + 1;
        list.Add(ordered[index].Json);
      }

      var detection = ReadDetection(connection, id);
      return new JsonObject
      {
        ["minnexItemId"] = id,
        ["version"] = generation.Version,
        ["quarterTurns"] = turns,
        ["collage"] = collage,
        ["detection"] = detection,
        ["readings"] = ReadReadings(connection, id),
        ["faces"] = list,
        ["unnamed"] = new JsonArray(UnnamedOnce(ordered.Select(face => (face.Json["faceId"]!.GetValue<string>(), face.Unnamed, face.Box)).ToList()).Select(faceId => (JsonNode)faceId).ToArray()),
        ["people"] = new JsonArray(generation.ItemOrdinal(id) is var item and >= 0 && item < session.Items.Count
            ? session.ItemPeople[item].Select(presence => (JsonNode)new JsonObject
            {
              ["personId"] = generation.PersonId(presence.Person),
              ["faced"] = presence.Faced,
              ["unmatchedRegion"] = presence.UnmatchedRegion,
            }).ToArray()
            : Array.Empty<JsonNode>()),
      };
    });
  }

  /// <summary>
  /// The unnamed faces of a photo, each once: every file of the photo has its own detected faces, so a
  /// face that lies where a face already counted lies (boxes that share half their area or more) is
  /// the same face in another file. A face that is named in one file does not wait in another.
  /// </summary>
  private static List<string> UnnamedOnce(IReadOnlyList<(string FaceId, bool Unnamed, (double X, double Y, double W, double H) Box)> faces)
  {
    static double Overlap((double X, double Y, double W, double H) a, (double X, double Y, double W, double H) b)
    {
      var width = Math.Min(a.X + (a.W / 2), b.X + (b.W / 2)) - Math.Max(a.X - (a.W / 2), b.X - (b.W / 2));
      var height = Math.Min(a.Y + (a.H / 2), b.Y + (b.H / 2)) - Math.Max(a.Y - (a.H / 2), b.Y - (b.H / 2));
      if (width <= 0 || height <= 0)
      {
        return 0;
      }

      var shared = width * height;
      return shared / ((a.W * a.H) + (b.W * b.H) - shared);
    }

    var seen = new List<(double X, double Y, double W, double H)>();
    var unnamed = new List<string>();
    // Named faces first, so their place is taken before the same face of another file is met.
    foreach (var face in faces.OrderBy(face => face.Unnamed))
    {
      if (seen.Any(box => Overlap(box, face.Box) >= 0.5))
      {
        continue;
      }

      seen.Add(face.Box);
      if (face.Unnamed)
      {
        unnamed.Add(face.FaceId);
      }
    }

    return unnamed;
  }

  /// <summary><c>people.familySuggestions</c>: links that follow from the links given, with the links each follows from.</summary>
  public JsonObject FamilySuggestions()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var registry = PeopleRegistry.Read(connection);
    return people.Read(generation => new JsonObject
    {
      ["suggestions"] = new JsonArray(FamilySuggestionsOf(generation, registry).Select(suggestion => (JsonNode)FamilySuggestionJson(generation, suggestion)).ToArray()),
    });
  }

  /// <summary><c>people.householdSuggestions</c>: persons who probably lived at a home: the owner's partner, and the children of anyone who lived there, for their child years.</summary>
  public JsonObject HouseholdSuggestions()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var registry = PeopleRegistry.Read(connection);
    return people.Read(generation =>
    {
      var homeIds = new OrdinalTable();
      var records = registry.HomeRecords(generation, homeIds);
      var graph = registry.Graph(generation);
      var rejections = registry.HomeRejections
          .Where(rejection => homeIds.TryGet(rejection.HomeId, out _))
          .Select(rejection => (homeIds.OrdinalOf(rejection.HomeId), generation.PersonOrdinal(rejection.PersonId)))
          .ToList();
      var suggestions = Households.Suggest(
          records,
          graph,
          person => LifeDate.Parse(generation.Person(person)?.Born),
          rejections,
          person => IsShown(generation, person),
          person => LifeDate.Parse(generation.Person(person)?.Died));
      var homes = registry.Homes.ToDictionary(home => home.Id, StringComparer.Ordinal);
      bool Concealed(string? other) => other is not null && generation.PersonOrdinal(other) is var ordinal and >= 0 && !IsShown(generation, ordinal);
      var shownSuggestions = suggestions.Where(suggestion => IsShown(generation, suggestion.ViaPerson)).ToArray();
      var countsByPair = shownSuggestions.GroupBy(suggestion => (suggestion.HomeId, suggestion.Person)).ToDictionary(group => group.Key, group => group.Count());
      return new JsonObject
      {
        ["suggestions"] = new JsonArray(shownSuggestions.Select(suggestion =>
        {
          var baseKey = $"{homeIds.IdOf(suggestion.HomeId)}|{generation.PersonId(suggestion.Person)}";
          var key = countsByPair[(suggestion.HomeId, suggestion.Person)] > 1
              ? $"{baseKey}|{suggestion.Span.From ?? string.Empty}..{suggestion.Span.To ?? string.Empty}"
              : baseKey;
          return (JsonNode)new JsonObject
          {
            ["key"] = key,
            ["homeId"] = homeIds.IdOf(suggestion.HomeId),
            // The home itself, so the page names it and adds the member without reading the person it is for.
            ["home"] = homes.TryGetValue(homeIds.IdOf(suggestion.HomeId), out var home) ? HomeJson(home, Concealed) : null,
            ["personId"] = generation.PersonId(suggestion.Person),
            ["isChild"] = suggestion.IsChild,
            ["from"] = suggestion.Span.From,
            ["to"] = suggestion.Span.To,
            ["via"] = new JsonObject { ["personId"] = generation.PersonId(suggestion.ViaPerson), ["kind"] = RelationshipKinds.KeyOf(suggestion.ViaKind) },
          };
        }).ToArray()),
      };
    });
  }

  /// <summary><c>people.familyTree</c>: the family around the user (or the person given), one row per generation, with suggested links dashed. Null without the user.</summary>
  public JsonObject? FamilyTree(string? personId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var registry = PeopleRegistry.Read(connection);
    return people.Read(generation =>
    {
      var root = generation.PersonOrdinal(personId ?? registry.Me);
      if (root < 0)
      {
        return null;
      }

      // A hidden person stands in the tree only when it is drawn around them, from their own page.
      bool Shown(int person) => person == root ? generation.Person(person)?.Active == true : IsShown(generation, person);
      // The link most likely set by mistake in each contradiction is left out, so the tree stays whole while it is shown.
      var conflicts = registry.FamilyConflicts(generation);
      var suspects = conflicts.Select(conflict => conflict.Links[0]).ToHashSet();
      var tree = FamilyTreeLayout.Build(root, registry.PersonLinks(generation).Where(link => !suspects.Contains(link)), FamilySuggestionsOf(generation, registry), Shown);
      var conflictsJson = ConflictsJson(generation, registry, _ => true, person => !Shown(person));
      if (tree is null)
      {
        return new JsonObject { ["personId"] = generation.PersonId(root), ["nodes"] = new JsonArray(), ["parentOf"] = new JsonArray(), ["partners"] = new JsonArray(), ["siblings"] = new JsonArray(), ["conflicts"] = conflictsJson };
      }

      JsonArray Edges(IReadOnlyList<FamilyTreeEdge> edges) => new(edges.Select(edge => (JsonNode)new JsonObject
      {
        ["from"] = generation.PersonId(edge.From),
        ["to"] = generation.PersonId(edge.To),
        ["suggestion"] = edge.Suggestion is null ? null : SuggestionKey(generation, edge.Suggestion),
      }).ToArray());
      return new JsonObject
      {
        ["personId"] = generation.PersonId(root),
        ["nodes"] = new JsonArray(tree.Nodes.Select(node => (JsonNode)new JsonObject
        {
          ["personId"] = generation.PersonId(node.Person),
          ["generation"] = node.Generation,
          ["row"] = node.Row,
          ["column"] = node.Column,
        }).ToArray()),
        ["parentOf"] = Edges(tree.ParentOf),
        ["partners"] = Edges(tree.Partners),
        ["siblings"] = Edges(tree.Siblings),
        ["widest"] = tree.Widest,
        ["rows"] = tree.Rows,
        ["conflicts"] = conflictsJson,
      };
    });
  }

  /// <summary>
  /// <c>people.circles</c>: who is in photos together. A shared moment is one minnex item (stacks
  /// are not known to this state); nodes are named persons in 2 or more moments and the most seen
  /// unknown groups; circles are communities of the graph without the user, each with what it shares
  /// and the offers for it. The answer is the JSON text of the answer kept (<see cref="KeptAnswer{T}"/>):
  /// worked out before answering when the people records changed, else answered from the last one while
  /// a new one is worked out in the background. With <paramref name="cameraOnly"/> only photos taken with a camera
  /// count: screenshots, saved and scanned images, and files without camera data, are left out.
  /// </summary>
  public (string Json, string Tag) Circles(string mode, bool cameraOnly = false)
  {
    string key;
    string wait;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      people.EnsureLoaded();
      people.CatchUp();
      (key, wait) = CirclesKey(connection);
    }

    var kept = cameraOnly ? cameraCircles.Get(key, wait, () => ComputeCircles(true)) : circles.Get(key, wait, () => ComputeCircles(false));
    var json = string.Create(CultureInfo.InvariantCulture, $"{{\"mode\":{System.Text.Json.JsonSerializer.Serialize(mode)},\"cameraOnly\":{(cameraOnly ? "true" : "false")},{kept.Json[1..]}");
    return (json, Tag(kept.Key + "|" + mode + "|" + cameraOnly));
  }

  private readonly KeptAnswer<KeptJson> circles = new(TimeSpan.FromSeconds(60));
  private readonly KeptAnswer<KeptJson> cameraCircles = new(TimeSpan.FromSeconds(60));

  /// <summary>The most photos the circles answer lists as maybe collages.</summary>
  private const int MostCollageCandidates = 60;

  /// <summary>A photo with this many faces or more may be a collage (a group photo of many people may too).</summary>
  private const int CollageFaceCount = 12;

  /// <summary>
  /// The minnex items not taken with a camera: no capture profile, an origin other than a camera (screenshot, saved
  /// from an app, scanned, none) or a scanner as the source.
  /// </summary>
  private static HashSet<string> NotCameraItems(SqliteConnection connection) => ItemIds(connection, """
      SELECT m.id FROM minnex_items AS m
      LEFT JOIN capture_profiles AS p ON p.revision_id = m.shown_revision_id
      WHERE p.revision_id IS NULL OR p.origin_kind <> 'camera' OR p.source_kind = 'scan';
      """);

  /// <summary>
  /// Which of the given minnex item IDs lack a camera capture profile (no profile, non-camera origin, or scan source).
  /// Parameterized PK-only lookup (minnex_items PK -> capture_profiles PK) for a small candidate batch.
  /// </summary>
  internal static HashSet<string> NotCameraAmong(SqliteConnection connection, IReadOnlyList<string> itemIds)
  {
    var ids = new HashSet<string>(StringComparer.Ordinal);
    if (itemIds.Count == 0)
    {
      return ids;
    }

    using var command = connection.CreateCommand();
    var placeholders = new string[itemIds.Count];
    for (var i = 0; i < itemIds.Count; i++)
    {
      var name = string.Create(CultureInfo.InvariantCulture, $"$p{i}");
      placeholders[i] = name;
      command.Parameters.AddWithValue(name, itemIds[i]);
    }

    command.CommandText = $"""
        SELECT m.id FROM minnex_items AS m
        LEFT JOIN capture_profiles AS p ON p.revision_id = m.shown_revision_id
        WHERE m.id IN ({string.Join(", ", placeholders)})
          AND (p.revision_id IS NULL OR p.origin_kind <> 'camera' OR p.source_kind = 'scan');
        """;
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids;
  }

  /// <summary>The ids a query gives in its first column.</summary>
  private static HashSet<string> ItemIds(SqliteConnection connection, string sql)
  {
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    var ids = new HashSet<string>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids;
  }

  /// <summary>An answer as JSON text, with the key it was worked out for.</summary>
  private sealed record KeptJson(string Key, string Json);

  /// <summary>
  /// What the circles are worked out from: the user's own changes to who is who (worked out before answering when they
  /// moved), and the learning state, what is out of sight and the changes the engine made.
  /// </summary>
  private (string Key, string Wait) CirclesKey(SqliteConnection connection)
  {
    var wait = UserPeopleStamp(connection).ToString(CultureInfo.InvariantCulture);
    return (string.Create(CultureInfo.InvariantCulture, $"{wait}|{people.Version}|{SightStamp()}|{PeopleInputs.ReadIntentCursor(connection)}"), wait);
  }

  private static string Tag(string key) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..32];

  /// <summary>
  /// Works out the circles: what they are made of is copied from the learning state under its lock, and the graph,
  /// its communities and their descriptions are worked out after it, so that answers are applied meanwhile. Collages
  /// never count; photos not taken with a camera count unless <paramref name="cameraOnly"/>. Photos with one person on
  /// two faces, then photos with 12 faces or more (the most faces first), are listed as maybe collages, unless the user
  /// said they are not.
  /// </summary>
  private KeptJson ComputeCircles(bool cameraOnly)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var (key, _) = CirclesKey(connection);
    var registry = PeopleRegistry.Read(connection);
    var notCamera = cameraOnly ? NotCameraItems(connection) : [];
    var notCollages = ItemIds(connection, "SELECT minnex_item_id FROM item_collage_rejections;");
    var input = people.Read(generation =>
    {
      var view = Views(generation);
      var session = generation.Session;
      var groupOf = new Dictionary<int, int>();
      var groupCoverFace = new Dictionary<int, int>();
      foreach (var listing in view.Listings)
      {
        groupCoverFace[listing.Group.Key] = UnknownGroupListing.BestCoverFace(
            session,
            listing.Group,
            face => !view.Veiled[session.Faces.Item[face]] && view.HasPicture(session.Faces.Item[face]));
        foreach (var face in listing.Group.Faces)
        {
          groupOf[face] = listing.Group.Key;
        }
      }

      var items = new List<CircleItem>();
      var (leftOutCamera, leftOutCollages) = (0, 0);
      var maybeCollages = new List<(int Item, int Twice, int TwiceCount, int Faces, int MaxSameIdentity, float SameIdentityMaxDy, uint QuadrantMask, float VerticalSpan)>();
      var boxes = session.Faces.Boxes;
      var ownerCounts = new Dictionary<int, int>();
      var ownerMinY = new Dictionary<int, float>();
      var ownerMaxY = new Dictionary<int, float>();
      var groupCounts = new Dictionary<int, int>();
      var groupMinY = new Dictionary<int, float>();
      var groupMaxY = new Dictionary<int, float>();
      for (var item = 1; item < session.Items.Count; item++)
      {
        var persons = session.ItemPeople[item].Select(presence => presence.Person).ToArray();
        var itemFaces = session.ItemFaces.FacesOf(item);
        var collage = session.Items[item].Surface == CaptureSurface.Collage;
        if (!collage && !view.Veiled[item] && itemFaces.Length >= 2 && !notCollages.Contains(generation.ItemId(item)))
        {
          ownerCounts.Clear();
          ownerMinY.Clear();
          ownerMaxY.Clear();
          groupCounts.Clear();
          groupMinY.Clear();
          groupMaxY.Clear();
          var twicePerson = -1;
          var twiceCount = 0;
          var maxSameIdentity = 0;
          var sameIdentityMaxDy = 0f;
          uint quadrantMask = 0;
          var minCy = float.MaxValue;
          var maxCy = float.MinValue;
          foreach (var face in itemFaces)
          {
            var hasBox = boxes is not null && (face * 4 + 1) < boxes.Length;
            float cx = 0f, cy = 0f;
            if (hasBox)
            {
              cx = boxes![face * 4];
              cy = boxes[face * 4 + 1];
              quadrantMask |= 1u << ((cx >= 0.5f ? 1 : 0) | (cy >= 0.5f ? 2 : 0));
              if (cy < minCy)
              {
                minCy = cy;
              }

              if (cy > maxCy)
              {
                maxCy = cy;
              }
            }

            var owner = session.Owner[face];
            if (owner >= 0)
            {
              var nextCount = ownerCounts.GetValueOrDefault(owner) + 1;
              ownerCounts[owner] = nextCount;
              if (nextCount >= 2 && (nextCount > twiceCount || (nextCount == twiceCount && (twicePerson < 0 || owner < twicePerson))))
              {
                twicePerson = owner;
                twiceCount = nextCount;
              }

              if (nextCount > maxSameIdentity)
              {
                maxSameIdentity = nextCount;
              }

              if (hasBox)
              {
                var lo = ownerMinY.TryGetValue(owner, out var prevMin) ? MathF.Min(prevMin, cy) : cy;
                var hi = ownerMaxY.TryGetValue(owner, out var prevMax) ? MathF.Max(prevMax, cy) : cy;
                ownerMinY[owner] = lo;
                ownerMaxY[owner] = hi;
                if (nextCount >= 2)
                {
                  sameIdentityMaxDy = MathF.Max(sameIdentityMaxDy, hi - lo);
                }
              }
            }
            else if (groupOf.TryGetValue(face, out var grp))
            {
              var nextCount = groupCounts.GetValueOrDefault(grp) + 1;
              groupCounts[grp] = nextCount;
              if (nextCount > maxSameIdentity)
              {
                maxSameIdentity = nextCount;
              }

              if (hasBox)
              {
                var lo = groupMinY.TryGetValue(grp, out var prevMin) ? MathF.Min(prevMin, cy) : cy;
                var hi = groupMaxY.TryGetValue(grp, out var prevMax) ? MathF.Max(prevMax, cy) : cy;
                groupMinY[grp] = lo;
                groupMaxY[grp] = hi;
                if (nextCount >= 2)
                {
                  sameIdentityMaxDy = MathF.Max(sameIdentityMaxDy, hi - lo);
                }
              }
            }
          }

          if (twicePerson >= 0 || itemFaces.Length >= CollageFaceCount)
          {
            var verticalSpan = minCy <= maxCy ? maxCy - minCy : 0f;
            maybeCollages.Add((item, twicePerson, twiceCount, itemFaces.Length, maxSameIdentity, sameIdentityMaxDy, quadrantMask, verticalSpan));
          }
        }

        if (persons.Length == 0 && itemFaces.Length == 0)
        {
          continue;
        }

        if (collage)
        {
          leftOutCollages++;
        }
        else if (notCamera.Contains(generation.ItemId(item)))
        {
          leftOutCamera++;
          continue;
        }

        var groups = new List<int>();
        foreach (var face in session.ItemFaces.FacesOf(item))
        {
          if (groupOf.TryGetValue(face, out var group) && !groups.Contains(group))
          {
            groups.Add(group);
          }
        }

        if (persons.Length > 0 || groups.Count > 0)
        {
          items.Add(new CircleItem(item, session.Items[item].CaptureTime, null, persons, groups, view.Veiled[item], session.Items[item].Surface == CaptureSurface.Collage));
        }
      }

      var count = generation.Persons.Count;
      var active = Enumerable.Range(0, count).Where(person => generation.Person(person)?.Active == true).ToHashSet();
      var names = Enumerable.Range(0, count).ToDictionary(person => person, person => generation.Person(person)?.Name);
      var hidden = new HashSet<int>(Enumerable.Range(0, view.Hidden.Length).Where(person => view.Hidden[person]));
      var workplaceMembers = new Dictionary<int, IReadOnlySet<int>>();
      var workplaceIds = new OrdinalTable();
      foreach (var workplace in registry.Workplaces)
      {
        workplaceMembers[workplaceIds.OrdinalOf(workplace.Id)] = workplace.Stints
            .Select(stint => generation.PersonOrdinal(stint.PersonId))
            .Where(person => person >= 0 && !hidden.Contains(person))
            .ToHashSet();
      }

      return (
          Generation: generation,
          Version: generation.Version,
          Items: items,
          LeftOut: (Camera: leftOutCamera, Collages: leftOutCollages),
          MaybeCollages: maybeCollages
              .OrderByDescending(entry => entry.MaxSameIdentity >= 3 || entry.SameIdentityMaxDy >= 0.28f)
              .ThenByDescending(entry => entry.MaxSameIdentity)
              .ThenByDescending(entry => entry.Twice >= 0)
              .ThenByDescending(entry => entry.Faces)
              .ThenBy(entry => entry.Item)
              .Select(entry => (
                  Id: generation.ItemId(entry.Item),
                  Twice: entry.Twice >= 0 ? generation.PersonId(entry.Twice) : null,
                  TwiceCount: entry.Twice >= 0 ? entry.TwiceCount : 0,
                  entry.Faces,
                  entry.MaxSameIdentity,
                  entry.SameIdentityMaxDy,
                  entry.QuadrantMask,
                  entry.VerticalSpan))
              .ToArray(),
          Me: generation.PersonOrdinal(registry.Me),
          Hidden: hidden,
          Links: registry.PersonLinks(generation),
          Active: active,
          Names: names,
          WorkplaceMembers: workplaceMembers,
          WorkplaceIds: workplaceIds,
          FaceIds: generation.FaceIds,
          GroupCoverFace: groupCoverFace);
    });

    var (generation, version, circleItems, leftOut, maybeCollages, me, hiddenPersons, links, activePersons, personNames, members, ids, faceIds, groupCoverFace) = input;
    var topCollages = maybeCollages.Take(MostCollageCandidates).ToArray();
    var notCameraCandidates = cameraOnly
        ? notCamera
        : NotCameraAmong(connection, topCollages.Select(photo => photo.Id).ToArray());
    var graph = SocialCircles.Graph(circleItems, me, hiddenPersons);
    var found = SocialCircles.FindCircles(graph);
    var bridges = CircleUntangle.Bridges(graph, found);
    var relationships = new RelationshipGraph(links, activePersons.Contains);
    var workplaceNames = registry.Workplaces.ToDictionary(workplace => workplace.Id, workplace => workplace.Name, StringComparer.Ordinal);
    string NodeKey(string node) => node[0] == 'p'
        ? "person:" + generation.PersonId(int.Parse(node.AsSpan(1), CultureInfo.InvariantCulture))
        : "group:" + faceIds[int.Parse(node.AsSpan(1), CultureInfo.InvariantCulture)];
    string? WorkplaceId(string? value) => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var workplace) ? ids.IdOf(workplace) : null;
    var list = new JsonArray();
    var index = 0;
    foreach (var circle in found)
    {
      var description = SocialCircles.Describe(graph, circle, relationships, me, personNames.GetValueOrDefault, members);
      var offers = CircleOffers.For(
          circle,
          me,
          relationships,
          members,
          person => registry.Circles.GetValueOrDefault(generation.PersonId(person) ?? string.Empty) ?? new List<string>(),
          (person, type, value) => generation.PersonId(person) is { } personId && registry.OfferRejections.Contains((personId, OfferKey(type, value, ids))));
      var workplaceValue = description.Rule == CircleNameRule.Workplace ? WorkplaceId(description.Value) : null;
      var (strength, share) = CircleUntangle.Strength(graph, circle);
      var periods = CircleUntangle.Periods(graph, circle);
      var oneDay = CircleUntangle.OneDay(graph, circle);
      list.Add(new JsonObject
      {
        ["index"] = index++,
        ["keys"] = new JsonArray(circle.Select(node => (JsonNode)NodeKey(node)).ToArray()),
        ["rule"] = description.Rule.ToString().ToLowerInvariant(),
        ["value"] = workplaceValue ?? description.Value,
        // The workplace's name, so the circle is named without reading its people.
        ["valueName"] = workplaceValue is null ? null : workplaceNames.GetValueOrDefault(workplaceValue),
        ["count"] = description.Count,
        ["namedMembers"] = description.NamedMembers,
        ["leadPersonIds"] = new JsonArray(description.LeadPersons.Select(person => (JsonNode)generation.PersonId(person)!).ToArray()),
        ["andOthers"] = description.AndOthers,
        ["moments"] = description.Moments,
        ["firstYear"] = description.FirstYear,
        ["lastYear"] = description.LastYear,
        ["years"] = new JsonObject(description.Years.Select(entry => KeyValuePair.Create(entry.Key.ToString(CultureInfo.InvariantCulture), (JsonNode?)entry.Value))),
        ["unnamed"] = description.Unnamed,
        ["strength"] = strength.ToString().ToLowerInvariant(),
        ["share"] = share,
        ["members"] = new JsonArray(CircleUntangle.Members(graph, circle).Select(span => (JsonNode)new JsonObject
        {
          ["key"] = NodeKey(span.Key),
          ["moments"] = span.Moments,
          ["firstYear"] = span.FirstYear,
          ["lastYear"] = span.LastYear,
        }).ToArray()),
        ["periods"] = periods is null ? null : new JsonArray(periods.Select(period => (JsonNode)new JsonObject
        {
          ["firstYear"] = period.FirstYear,
          ["lastYear"] = period.LastYear,
          ["moments"] = period.Moments,
          ["keys"] = new JsonArray(period.Keys.Select(node => (JsonNode)NodeKey(node)).ToArray()),
        }).ToArray()),
        ["oneDay"] = oneDay?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        ["offers"] = new JsonArray(offers.Select(offer =>
        {
          var place = offer.Type == CircleOfferType.Workplace ? WorkplaceId(offer.Value) : null;
          return (JsonNode)new JsonObject
          {
            ["type"] = offer.Type.ToString().ToLowerInvariant(),
            ["value"] = place ?? offer.Value,
            ["valueName"] = place is null ? null : workplaceNames.GetValueOrDefault(place),
            ["have"] = new JsonArray(offer.Have.Select(person => (JsonNode)generation.PersonId(person)!).ToArray()),
            ["rest"] = new JsonArray(offer.Rest.Select(person => (JsonNode)generation.PersonId(person)!).ToArray()),
          };
        }).ToArray()),
      });
    }

    var json = new JsonObject
    {
      ["version"] = version,
      ["me"] = graph.Me is null ? null : NodeKey(graph.Me),
      ["nodes"] = new JsonArray(graph.Nodes.Select(node => (JsonNode)new JsonObject
      {
        ["key"] = NodeKey(node.Key),
        ["personId"] = node.IsPerson ? generation.PersonId(node.Person) : null,
        ["groupId"] = node.IsPerson ? null : faceIds[node.Group],
        ["coverFaceId"] = node.IsPerson ? null : faceIds[groupCoverFace.GetValueOrDefault(node.Group, node.Group)],
        ["moments"] = node.Moments,
        ["years"] = new JsonObject(node.Years.Select(entry => KeyValuePair.Create(entry.Key.ToString(CultureInfo.InvariantCulture), (JsonNode?)entry.Value))),
      }).ToArray()),
      ["edges"] = new JsonArray(graph.Edges.Select(edge => (JsonNode)new JsonObject { ["a"] = NodeKey(edge.A), ["b"] = NodeKey(edge.B), ["weight"] = edge.Weight }).ToArray()),
      ["circles"] = list,
      ["bridges"] = new JsonArray(bridges.Select(bridge => (JsonNode)new JsonObject
      {
        ["key"] = NodeKey(bridge.Key),
        ["own"] = bridge.Own,
        ["links"] = new JsonArray(bridge.Links.Select(link => (JsonNode)new JsonObject
        {
          ["circle"] = link.Circle,
          ["moments"] = link.Moments,
          ["firstYear"] = link.FirstYear,
          ["lastYear"] = link.LastYear,
        }).ToArray()),
      }).ToArray()),
      ["leftOut"] = new JsonObject { ["notCamera"] = leftOut.Camera, ["collages"] = leftOut.Collages },
      ["recurringUnnamedTotal"] = graph.TotalUnknownRecurringGroups,
      ["maybeCollages"] = new JsonObject
      {
        ["total"] = maybeCollages.Length,
        // Each with why: the person on two or more faces, else only its number of faces, plus collage suggestion signals.
        ["photos"] = new JsonArray(topCollages.Select(photo =>
        {
          var isNotCamera = notCameraCandidates.Contains(photo.Id);
          var suggested = photo.MaxSameIdentity >= 3
              || photo.SameIdentityMaxDy >= 0.28f
              || (isNotCamera && (photo.Twice is not null
                  || (System.Numerics.BitOperations.PopCount(photo.QuadrantMask) >= 3 && photo.VerticalSpan >= 0.35f)));
          return (JsonNode)new JsonObject
          {
            ["minnexItemId"] = photo.Id,
            ["twicePersonId"] = photo.Twice,
            ["twiceCount"] = photo.TwiceCount,
            ["faces"] = photo.Faces,
            ["suggested"] = suggested,
            ["notCamera"] = isNotCamera,
          };
        }).ToArray()),
      },
    };
    return new KeptJson(key, json.ToJsonString());
  }

  /// <summary>
  /// <c>places.peopleGo</c>: places people keep coming back to, from the minnex items with their own
  /// position and a capture time, with a hint, radius, days, people and representatives; places a
  /// home, workplace or user place covers are marked covered. Every place is worked out at once and kept
  /// (<see cref="KeptAnswer{T}"/>); a request takes its share of them.
  /// </summary>
  public JsonObject PlacesPeopleGo(bool includeCovered, int limit)
  {
    string key;
    string wait;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      people.EnsureLoaded();
      people.CatchUp();
      (key, wait) = PlacesGoKey(connection);
    }

    var kept = placesGo.Get(key, wait, ComputePlacesGo);
    var asked = kept.Places.Where(place => includeCovered || !place.Covered).ToList();
    return new JsonObject
    {
      ["version"] = kept.Version,
      ["total"] = asked.Count,
      ["places"] = new JsonArray(asked.Take(limit).Select(place => (JsonNode)new JsonObject
      {
        ["key"] = place.Key,
        ["latitude"] = place.Latitude,
        ["longitude"] = place.Longitude,
        ["radiusM"] = place.RadiusM,
        ["days"] = place.Days,
        ["firstDay"] = place.FirstDay,
        ["lastDay"] = place.LastDay,
        ["hint"] = place.Hint.ToString().ToLowerInvariant(),
        ["pattern"] = place.Pattern.ToString().ToLowerInvariant(),
        ["visits"] = place.Visits,
        ["name"] = place.Name,
        ["people"] = new JsonArray(place.People.Select(entry => (JsonNode)new JsonObject { ["personId"] = kept.Persons.IdOf(entry.Person), ["count"] = entry.Count }).ToArray()),
        ["covered"] = place.Covered,
        ["minnexItemCount"] = place.ItemCount,
        ["representatives"] = new JsonArray(place.Representatives.Select(item => (JsonNode)kept.ItemIds.IdOf(item)).ToArray()),
      }).ToArray()),
    };
  }

  private readonly KeptAnswer<KeptPlaces> placesGo = new(TimeSpan.FromSeconds(30));

  /// <summary>Every place people keep coming back to, covered ones too, with the tables that name their people and photos.</summary>
  private sealed record KeptPlaces(long Version, IReadOnlyList<RecurringPlace> Places, OrdinalTable Persons, OrdinalTable ItemIds);

  /// <summary>
  /// What the places people go are worked out from: the user's own changes to who is who, with the places of their own
  /// and those they said are none (worked out before answering when they moved); and the learning state, what is out
  /// of sight, the minnex items of the library and every other change, such as the places and times the user gave them.
  /// </summary>
  private (string Key, string Wait) PlacesGoKey(SqliteConnection connection)
  {
    var wait = UserPeopleStamp(connection).ToString(CultureInfo.InvariantCulture);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT COALESCE((SELECT MAX(ordinal) FROM minnex_items), 0);";
    var items = command.ExecuteScalar() is long ordinal ? ordinal : 0;
    return (string.Create(CultureInfo.InvariantCulture, $"{wait}|{people.Version}|{SightStamp()}|{items}|{PeopleInputs.ReadIntentCursor(connection)}"), wait);
  }

  /// <summary>
  /// Works out every place people go: the located minnex items are read, the people in each are copied from the
  /// learning state under its lock, and the places are found after it.
  /// </summary>
  private KeptPlaces ComputePlacesGo()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var registry = PeopleRegistry.Read(connection);
    var located = ReadLocatedItems(connection);
    var userPlaces = ReadCircles(connection, "SELECT latitude, longitude, radius_m FROM user_places WHERE state = 'active' AND latitude IS NOT NULL AND longitude IS NOT NULL AND radius_m IS NOT NULL;");
    var dismissals = ReadCircles(connection, "SELECT latitude, longitude, radius_m FROM recurring_place_dismissals;");
    var itemIds = new OrdinalTable();
    var (version, persons, items, hiddenIds) = people.Read(generation =>
    {
      var view = Views(generation);
      var session = generation.Session;
      var list = new List<RecurringPlaceItem>(located.Count);
      foreach (var (minnexItemId, latitude, longitude, time, pickScore, photoLike) in located)
      {
        var item = generation.ItemOrdinal(minnexItemId);
        var inState = item >= 0 && item < session.Items.Count;
        list.Add(new RecurringPlaceItem(
            itemIds.OrdinalOf(minnexItemId),
            latitude,
            longitude,
            time,
            inState ? session.ItemPeople[item].Select(presence => presence.Person).ToArray() : null,
            Veiled: inState && view.Veiled[item],
            PickScore: pickScore,
            PhotoLike: photoLike));
      }

      var hidden = new HashSet<string>(StringComparer.Ordinal);
      for (var person = 0; person < view.Hidden.Length; person++)
      {
        if (view.Hidden[person] && generation.PersonId(person) is { } personId)
        {
          hidden.Add(personId);
        }
      }

      return (generation.Version, generation.Persons, list, hidden);
    });

    var covers = registry.Homes
        .Where(home => home.Latitude is not null && home.Longitude is not null
            && home.Stays.Any(stay => !hiddenIds.Contains(stay.PersonId)))
        .Select(home => new PlaceCircle(home.Latitude!.Value, home.Longitude!.Value, home.RadiusM ?? 80))
        .Concat(registry.Workplaces
            .Where(workplace => workplace.Stints.Count == 0 || workplace.Stints.Any(stint => !hiddenIds.Contains(stint.PersonId)))
            .SelectMany(workplace => workplace.Sites)
            .Where(site => site.Latitude is not null && site.Longitude is not null)
            .Select(site => new PlaceCircle(site.Latitude!.Value, site.Longitude!.Value, site.RadiusM ?? 150)))
        .ToList();
    var places = RecurringPlaces.Find(items, Array.Empty<VisitRecord>(), covers, userPlaces, dismissals).ToList();
    return new KeptPlaces(version, places, persons, itemIds);
  }

  /// <summary>
  /// Persons the People page knows: not merged or removed. A person in no photo you can see (one named in files of an
  /// undone import, one made by hand) stays, listed apart from the others, as do the people you hid.
  /// </summary>
  private static List<int> ShownPersons(PeopleGeneration generation, PeopleViews view)
  {
    var shown = new List<int>();
    for (var person = 0; person < generation.Persons.Count; person++)
    {
      if (generation.Person(person) is { Active: true })
      {
        shown.Add(person);
      }
    }

    return shown;
  }

  /// <summary>
  /// A person's first word, unless another shown person has the same first word; then the full name. A hidden person
  /// shares a first word with nobody, so their name never changes how another's reads.
  /// </summary>
  private static Dictionary<int, string> ShortNames(PeopleGeneration generation, IReadOnlyList<int> shown)
  {
    static string First(string? name) => (name ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
    var counts = shown.Where(person => IsShown(generation, person)).GroupBy(person => First(generation.Person(person)?.Name), StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
    return shown.ToDictionary(person => person, person =>
    {
      var name = generation.Person(person)?.Name ?? string.Empty;
      return counts.GetValueOrDefault(First(name)) > 1 ? name : First(name);
    });
  }

  /// <summary>An offer's key as a rejection stores it: its type and the value the app is given ("workplace|&lt;id&gt;").</summary>
  private static string OfferKey(CircleOfferType type, string value, OrdinalTable workplaceIds) =>
      type.ToString().ToLowerInvariant() + "|" + (type == CircleOfferType.Workplace && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var workplace) ? workplaceIds.IdOf(workplace) : value);

  private static JsonObject PersonJson(PeopleGeneration generation, PeopleViews view, PeopleRegistry registry, RelationshipGraph graph, int person, int me, IReadOnlyDictionary<int, string> shortNames)
  {
    var record = generation.Person(person)!;
    var relation = me >= 0 && me != person ? graph.RelationTo(person, me) : null;
    var portrait = view.Portraits.TryGetValue(person, out var found) ? found : (Portrait?)null;
    return new JsonObject
    {
      ["id"] = record.Id,
      ["name"] = record.Name,
      ["shortName"] = shortNames.GetValueOrDefault(person) ?? record.Name,
      ["alsoCalled"] = new JsonArray((registry.Aliases.GetValueOrDefault(record.Id) ?? new List<string>()).Select(alias => (JsonNode)alias).ToArray()),
      ["contactRefs"] = new JsonArray((registry.Contacts.GetValueOrDefault(record.Id) ?? new List<ContactRef>()).Select(contactRef => (JsonNode)contactRef.ToJson()).ToArray()),
      ["sex"] = record.Sex,
      ["born"] = record.Born,
      ["died"] = record.Died,
      ["favourite"] = record.Favourite,
      ["hidden"] = record.Hidden,
      ["state"] = record.State,
      ["mergedInto"] = record.MergedInto,
      ["createdBy"] = record.CreatedBy,
      ["isMe"] = person == me,
      ["circles"] = new JsonArray((registry.Circles.GetValueOrDefault(record.Id) ?? new List<string>()).Select(circle => (JsonNode)circle).ToArray()),
      ["relationToMe"] = relation is { } kind ? new JsonObject { ["kind"] = RelationshipKinds.KeyOf(kind), ["derived"] = graph.DirectLink(person, me) is null or RelationshipKind.InLaw } : null,
      ["photoCount"] = person < view.PhotoCounts.Length ? view.PhotoCounts[person] : 0,
      ["faceCount"] = person < view.FaceCounts.Length ? view.FaceCounts[person] : 0,
      ["firstYear"] = person < view.FirstYear.Length ? view.FirstYear[person] : null,
      ["lastYear"] = person < view.LastYear.Length ? view.LastYear[person] : null,
      ["portrait"] = portrait is { } p
          ? p.IsPhoto
              ? new JsonObject { ["minnexItemId"] = generation.ItemId(p.Item) }
              : new JsonObject
              {
                ["faceId"] = p.Face >= 0 ? generation.FaceIds[p.Face] : null,
                ["minnexItemId"] = generation.ItemId(p.Item),
                ["box"] = Box(p.CentreX, p.CentreY, p.Width, p.Height),
              }
          : null,
    };
  }

  /// <summary>The naming counts: the groups to name are those "Who is this?" lists, the faces to confirm those "Is this…?" offers.</summary>
  /// <remarks>
  /// <c>people</c> counts persons only; the groups, the faces named for you, the faces to confirm and the set-aside counts
  /// are of every learning set, and the set-aside counts say which part of them are animals' faces.
  /// </remarks>
  private static JsonObject NamingJson(NamingCounts counts, IReadOnlyList<UnknownGroupListing> toName, int facesToConfirm, int people, bool automaticNaming) => new()
  {
    ["people"] = people,
    ["recurringGroups"] = toName.Count(listing => listing.Recurring),
    ["oneDayGroups"] = toName.Count(listing => !listing.Recurring),
    ["namedForYou"] = counts.AutomaticallyNamedFaces,
    ["facesToConfirm"] = facesToConfirm,
    ["setAsideByUser"] = counts.SetAsideByUser,
    ["setAsideAsLookAlikes"] = counts.SetAsideAsLookAlikes,
    ["setAsideAnimalsByUser"] = counts.SetAsideAnimalsByUser,
    ["setAsideAnimalsAsLookAlikes"] = counts.SetAsideAnimalsAsLookAlikes,
    ["automaticNaming"] = automaticNaming ? "on" : "off",
  };

  /// <summary>
  /// One unknown group as a card or a page of its sheet: what it is, counted over its faces that are not veiled, and
  /// its tiles from <paramref name="offset"/>, with the first face of the tile after them. One pass over the review
  /// order folds the faces into tiles. With <paramref name="seenSets"/>, the tiles of those twin sets are left out and
  /// each tile says whether it is a lead face.
  /// </summary>
  private JsonObject GroupJson(PeopleGeneration generation, PeopleViews view, UnknownGroupListing listing, int offset, int limit, IReadOnlySet<int>? seenSets = null)
  {
    var faces = generation.Session.Faces;
    var tiles = new List<List<int>>();
    var weak = new List<bool>();
    var lead = new List<bool>();
    var tileOf = new Dictionary<int, int>();
    var visible = 0;
    var leadTiles = 0;
    for (var at = 0; at < listing.ReviewOrder.Length; at++)
    {
      var face = listing.ReviewOrder[at];
      if (view.Veiled[faces.Item[face]] || !view.HasPicture(faces.Item[face]))
      {
        continue;
      }

      visible++;
      var set = generation.TwinSet.Length > face ? generation.TwinSet[face] : face;
      if (seenSets?.Contains(set) == true)
      {
        continue;
      }

      if (tileOf.TryGetValue(set, out var tile))
      {
        tiles[tile].Add(face);
        continue;
      }

      tileOf[set] = tiles.Count;
      tiles.Add(new List<int> { face });
      weak.Add(listing.WeakInOrder[at]);
      lead.Add(at < listing.LeadCount);
      leadTiles += at < listing.LeadCount ? 1 : 0;
    }

    var owner = SheetOwner(generation, view, listing);
    var page = new JsonArray();
    var from = Math.Max(0, offset);
    var end = (int)Math.Min(tiles.Count, (long)from + Math.Max(0, limit));
    for (var index = from; index < end; index++)
    {
      var json = TileJson(generation, tiles[index].ToArray());
      json["weak"] = weak[index];
      if (seenSets is not null)
      {
        json["lead"] = lead[index];
      }

      page.Add(json);
    }

    return new JsonObject
    {
      ["groupId"] = generation.FaceIds[listing.Group.Key],
      ["kind"] = FaceSets.KindOf(generation.SetOfFace(listing.Group.Key)),
      ["species"] = FaceSets.SpeciesOf(generation.SetOfFace(listing.Group.Key)),
      ["faceCount"] = visible,
      ["tileCount"] = tiles.Count,
      ["leadCount"] = leadTiles,
      ["items"] = listing.Items,
      ["days"] = listing.Days,
      ["recurring"] = listing.Recurring,
      ["firstYear"] = listing.FirstYear,
      ["lastYear"] = listing.LastYear,
      // The person the faces look clearly like is not also listed as someone they are often with.
      ["oftenWith"] = new JsonArray(listing.OftenWith.Where(person => IsNamedOnFaces(generation, person) && person != owner?.Person).Select(person => (JsonNode)generation.PersonId(person)!).ToArray()),
      ["tagged"] = new JsonArray(listing.Tagged.Where(entry => IsNamedOnFaces(generation, entry.Person)).Select(entry => (JsonNode)new JsonObject { ["personId"] = generation.PersonId(entry.Person), ["count"] = entry.Count }).ToArray()),
      ["likelyPersonId"] = listing.LikelyPerson >= 0 && IsNamedOnFaces(generation, listing.LikelyPerson) ? generation.PersonId(listing.LikelyPerson) : null,
      ["clearlyPerson"] = owner is { } clearly ? new JsonObject { ["personId"] = generation.PersonId(clearly.Person), ["likeness"] = Round(clearly.Likeness) } : null,
      ["tiles"] = page,
      ["following"] = end < tiles.Count ? generation.FaceIds[tiles[end][0]] : null,
    };
  }

  /// <summary>
  /// The person a group's sheet says its faces clearly are: the group's owner when at least one of its faces may be
  /// offered as them by the conditions "Is this…?" applies to each face (<see cref="SuggestedFaces.MayBe"/>), also when
  /// the owner is named by face in the photos of those faces, as a name there may be on the wrong face. Never a hidden
  /// person.
  /// </summary>
  private static GroupOwner? SheetOwner(PeopleGeneration generation, PeopleViews view, UnknownGroupListing listing) =>
      view.OwnerOf(listing) is { } owner && IsNamedOnFaces(generation, owner.Person)
          && listing.ReviewOrder.Any(face => Sidecar.SuggestedFaces.MayBe(generation, view, face, owner.Person))
          ? owner
          : null;

  /// <summary>Faces of a list that are not in a minnex item a hidden person veils and already have a thumbnail.</summary>
  private static List<int> VisibleFaces(PeopleGeneration generation, PeopleViews view, IEnumerable<int> faces) =>
      faces.Where(face => !view.Veiled[generation.Session.Faces.Item[face]] && view.HasPicture(generation.Session.Faces.Item[face])).ToList();

  /// <summary>Faces folded into tiles by twin set, in the order given; a tile's first face stands for the rest.</summary>
  private static List<int[]> Tiles(PeopleGeneration generation, IReadOnlyList<int> faces)
  {
    var tiles = new List<List<int>>();
    var tileOf = new Dictionary<int, int>();
    foreach (var face in faces)
    {
      var set = generation.TwinSet.Length > face ? generation.TwinSet[face] : face;
      if (tileOf.TryGetValue(set, out var tile))
      {
        tiles[tile].Add(face);
      }
      else
      {
        tileOf[set] = tiles.Count;
        tiles.Add(new List<int> { face });
      }
    }

    return tiles.Select(tile => tile.ToArray()).ToList();
  }

  private static JsonObject TileJson(PeopleGeneration generation, int[] tile)
  {
    var row = tile[0];
    var boxes = generation.Session.Faces.Boxes!;
    var set = generation.SetOfFace(row);
    return new JsonObject
    {
      ["faceId"] = generation.FaceIds[row],
      // The face's kind and species, so a sheet names people's faces with people and an animal's with pets, its species first.
      ["kind"] = FaceSets.KindOf(set),
      ["species"] = FaceSets.SpeciesOf(set),
      ["minnexItemId"] = generation.ItemId(generation.Session.Faces.Item[row]),
      ["capturedAt"] = generation.Session.Items[generation.Session.Faces.Item[row]].CaptureTime?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
      ["box"] = Box(boxes[row * 4], boxes[(row * 4) + 1], boxes[(row * 4) + 2], boxes[(row * 4) + 3]),
      ["twins"] = new JsonArray(tile.Skip(1).Select(twin => (JsonNode)generation.FaceIds[twin]).ToArray()),
    };
  }

  private static JsonArray TwinsJson(PeopleGeneration generation, int row)
  {
    var twins = new JsonArray();
    if (generation.TwinSet.Length <= row || generation.TwinSize[generation.TwinSet[row]] < 2)
    {
      return twins;
    }

    foreach (var other in generation.TwinsOf(row))
    {
      if (other != row)
      {
        twins.Add(generation.FaceIds[other]);
      }
    }

    return twins;
  }

  /// <summary>What a name field offers besides the faces; a hidden person is never offered, except on their own sheet.</summary>
  private static NameCandidateContext Context(PeopleGeneration generation, PeopleViews view, PeopleRegistry registry, string? aboutPersonId, IReadOnlyList<string>? excludedPersonIds)
  {
    var about = generation.PersonOrdinal(aboutPersonId);
    var excluded = excludedPersonIds?.Select(generation.PersonOrdinal).Where(person => person >= 0).ToHashSet() ?? new HashSet<int>();
    for (var person = 0; person < view.Hidden.Length; person++)
    {
      if (view.Hidden[person] && person != about)
      {
        excluded.Add(person);
      }
    }

    return new(registry.Graph(generation), view.TimeIndex, generation.PersonOrdinal(registry.Me), about, excluded);
  }

  private static JsonArray CandidatesJson(PeopleGeneration generation, IReadOnlyList<NameCandidate> candidates, Func<NameCandidate, JsonArray?>? photosWith = null) => new(candidates.Select(candidate => (JsonNode)new JsonObject
  {
    ["personId"] = generation.PersonId(candidate.Person),
    ["name"] = generation.Person(candidate.Person)?.Name,
    ["score"] = Round(candidate.Score),
    ["likeness"] = candidate.Likeness is { } likeness ? Round(likeness) : null,
    ["reasons"] = new JsonArray(candidate.Reasons.Select(reason => (JsonNode)new JsonObject
    {
      ["kind"] = reason.Kind switch
      {
        NameCandidateReasonKind.Tagged => "tagged",
        NameCandidateReasonKind.LooksAlike => "looks_alike",
        NameCandidateReasonKind.Relation => "relation",
        NameCandidateReasonKind.YourFamily => "your_family",
        NameCandidateReasonKind.Around => "around",
        NameCandidateReasonKind.InCollage => "in_collage",
        NameCandidateReasonKind.Together => "together",
        _ => "suggested",
      },
      ["taggedCount"] = reason.Kind is NameCandidateReasonKind.Tagged or NameCandidateReasonKind.Together ? reason.TaggedCount : null,
      ["itemCount"] = reason.Kind is NameCandidateReasonKind.Tagged or NameCandidateReasonKind.InCollage or NameCandidateReasonKind.Together ? reason.ItemCount : null,
      ["minnexItemIds"] = reason.Kind == NameCandidateReasonKind.Together ? photosWith?.Invoke(candidate) : null,
      ["relationship"] = reason.Relationship is { } kind ? RelationshipKinds.KeyOf(kind) : null,
      ["otherPersonId"] = reason.OtherPerson >= 0 ? generation.PersonId(reason.OtherPerson) : null,
    }).ToArray()),
  }).ToArray());

  /// <summary>
  /// The family suggestions of the stored links, without the link most likely set by mistake in each contradiction:
  /// nothing is suggested because of it.
  /// </summary>
  private static IReadOnlyList<FamilySuggestion> FamilySuggestionsOf(PeopleGeneration generation, PeopleRegistry registry) =>
      People.FamilySuggestions.Compute(
          registry.PersonLinks(generation).Except(registry.FamilyConflicts(generation).Select(conflict => conflict.Links[0])),
          registry.LinkRejections
              .Where(rejection => RelationshipKinds.TryParse(rejection.Kind, out _))
              .Select(rejection =>
              {
                RelationshipKinds.TryParse(rejection.Kind, out var kind);
                return new LinkRejection(generation.PersonOrdinal(rejection.A), generation.PersonOrdinal(rejection.B), kind);
              }),
          person => IsShown(generation, person));

  /// <summary>Whether a person may be named on a surface about others: not merged or removed, and not hidden.</summary>
  private static bool IsShown(PeopleGeneration generation, int person) => generation.Person(person) is { Active: true, Hidden: false };

  /// <summary>A person or a pet the face surfaces may name: one that exists and is not hidden.</summary>
  private static bool IsNamedOnFaces(PeopleGeneration generation, int person) =>
      generation.Person(person) is { Exists: true, Hidden: false } record && (record.Active || record.IsPet);

  /// <summary>
  /// The contradictions among the family links that <paramref name="about"/> picks, without those that name someone the
  /// user hid: each with its links, "a is b's kind", the likeliest mistake first.
  /// </summary>
  private static JsonArray ConflictsJson(PeopleGeneration generation, PeopleRegistry registry, Func<FamilyConflict, bool> about, Func<int, bool> concealed) =>
      new(registry.FamilyConflicts(generation)
          .Where(conflict => about(conflict) && !conflict.Links.Any(link => concealed(link.A) || concealed(link.B)))
          .Select(conflict => (JsonNode)new JsonObject
          {
            ["kind"] = conflict.Kind switch
            {
              FamilyConflictKind.MoreThanTwoParents => "parents",
              FamilyConflictKind.Generations => "generations",
              _ => "inlaw",
            },
            ["links"] = new JsonArray(conflict.Links.Select(link => (JsonNode)new JsonObject
            {
              ["a"] = generation.PersonId(link.A),
              ["b"] = generation.PersonId(link.B),
              ["kind"] = RelationshipKinds.KeyOf(link.Kind),
            }).ToArray()),
          }).ToArray());

  private static JsonObject FamilySuggestionJson(PeopleGeneration generation, FamilySuggestion suggestion) => new()
  {
    ["key"] = $"{generation.PersonId(suggestion.A)}|{generation.PersonId(suggestion.B)}|{RelationshipKinds.KeyOf(suggestion.Kind)}",
    ["a"] = generation.PersonId(suggestion.A),
    ["b"] = generation.PersonId(suggestion.B),
    ["kind"] = RelationshipKinds.KeyOf(suggestion.Kind),
    ["because"] = new JsonArray(suggestion.Because.Select(link => (JsonNode)new JsonObject
    {
      ["a"] = generation.PersonId(link.A),
      ["b"] = generation.PersonId(link.B),
      ["kind"] = RelationshipKinds.KeyOf(link.Kind),
    }).ToArray()),
  };

  /// <summary>A family suggestion's key with person ids for the person numbers the tree layout uses.</summary>
  private static string SuggestionKey(PeopleGeneration generation, string key)
  {
    var parts = key.Split('|');
    return parts.Length == 3 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var a) && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var b)
        ? $"{generation.PersonId(a)}|{generation.PersonId(b)}|{parts[2]}"
        : key;
  }

  private static Dictionary<string, int> HomePhotoCounts(SqliteConnection connection, IReadOnlyCollection<string> homeIds)
  {
    var counts = new Dictionary<string, int>(StringComparer.Ordinal);
    if (homeIds.Count == 0)
    {
      return counts;
    }

    using (var check = connection.CreateCommand())
    {
      check.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'item_at_places');";
      if (Convert.ToInt64(check.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
      {
        return counts;
      }
    }

    var (joins, condition) = ShownItems.Joined("at.minnex_item_id");
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        WITH kept_out(id) AS MATERIALIZED ({ShownItems.KeptOutSet})
        SELECT at.target_id, COUNT(DISTINCT at.minnex_item_id)
        FROM json_each($ids) AS wanted
        INNER JOIN item_at_places AS at ON at.target_id = wanted.value AND at.target_kind = 'home'
        {joins}
        WHERE {condition}
        GROUP BY at.target_id;
        """;
    command.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(homeIds));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      counts[reader.GetString(0)] = reader.GetInt32(1);
    }

    return counts;
  }

  private static JsonObject HomeJson(StoredHome home, Func<string?, bool> concealed, IReadOnlyDictionary<string, int>? photoCounts = null) => new()
  {
    ["id"] = home.Id,
    ["kind"] = home.Kind,
    ["label"] = home.Label,
    ["latitude"] = home.Latitude,
    ["longitude"] = home.Longitude,
    ["radiusM"] = home.RadiusM,
    ["photoCount"] = photoCounts?.GetValueOrDefault(home.Id, 0) ?? 0,
    ["stays"] = new JsonArray(home.Stays.Where(stay => !concealed(stay.PersonId)).Select(stay => (JsonNode)new JsonObject
    {
      ["id"] = stay.Id,
      ["personId"] = stay.PersonId,
      ["from"] = stay.From,
      ["to"] = stay.To,
    }).ToArray()),
  };

  /// <summary>The few facts a page needs to name and picture a person: what <c>people.cards</c> answers for them.</summary>
  private static JsonObject CardJson(PeopleGeneration generation, PeopleViews view, int person, int me, IReadOnlyDictionary<int, string> shortNames)
  {
    var record = generation.Person(person)!;
    var face = view.Portraits.TryGetValue(person, out var portrait) && !portrait.IsPhoto && portrait.Face >= 0 ? generation.FaceIds[portrait.Face] : null;
    var card = new JsonObject
    {
      ["id"] = record.Id,
      ["name"] = record.Name,
      ["shortName"] = shortNames.GetValueOrDefault(person) ?? record.Name,
      ["hidden"] = record.Hidden,
      ["isMe"] = person == me,
      ["portrait"] = face is null ? null : new JsonObject { ["faceId"] = face },
    };
    if (!string.IsNullOrWhiteSpace(record.Born))
    {
      card["born"] = record.Born;
    }

    if (!string.IsNullOrWhiteSpace(record.Died))
    {
      card["died"] = record.Died;
    }

    return card;
  }

  /// <summary>A workplace with the stints of one person there and all its sites.</summary>
  private static JsonObject WorkplaceJson(StoredWorkplace workplace, string personId) => new()
  {
    ["id"] = workplace.Id,
    ["name"] = workplace.Name,
    ["type"] = workplace.Type,
    ["stints"] = new JsonArray(workplace.Stints.Where(stint => stint.PersonId == personId).Select(stint => (JsonNode)new JsonObject { ["id"] = stint.Id, ["from"] = stint.From, ["to"] = stint.To }).ToArray()),
    ["sites"] = new JsonArray(workplace.Sites.Select(site => (JsonNode)new JsonObject { ["id"] = site.Id, ["latitude"] = site.Latitude, ["longitude"] = site.Longitude, ["radiusM"] = site.RadiusM, ["label"] = site.Label, ["kind"] = site.Kind }).ToArray()),
  };

  private static string InverseKey(string kind) => RelationshipKinds.TryParse(kind, out var parsed) ? RelationshipKinds.KeyOf(RelationshipKinds.Inverse(parsed)) : kind;

  private static int BandOrder(FaceFitBand band) => band switch
  {
    FaceFitBand.LookAgain => 0,
    FaceFitBand.Probably => 1,
    FaceFitBand.NamedForYou => 2,
    _ => 3,
  };

  private static int LookAgainPriority(FaceFit fit)
  {
    if (fit.Band != FaceFitBand.LookAgain)
    {
      return 0;
    }

    return fit.AgeCheck.Kind switch
    {
      FaceAgeCheckKind.BeforeBirth or FaceAgeCheckKind.AfterDeath => 0,
      _ when fit.OtherPerson >= 0 => 1,
      FaceAgeCheckKind.AgeMismatch => 2,
      _ => 3,
    };
  }

  private static double LookAgainSeverity(FaceFit fit)
  {
    if (fit.Band != FaceFitBand.LookAgain)
    {
      return 0.0;
    }

    return LookAgainPriority(fit) switch
    {
      0 => fit.OtherPerson >= 0 ? -(fit.OtherLikeness - fit.Likeness) : 0.0,
      1 => -(fit.OtherLikeness - fit.Likeness),
      2 => fit.AgeCheck is { ExpectedAge: { } expected, EstimatedAge: { } estimated }
          ? -Math.Abs(expected - estimated)
          : 0.0,
      _ => 0.0,
    };
  }

  private static JsonObject? AgeCheckJson(FaceAgeCheck check)
  {
    var reason = check.Kind switch
    {
      FaceAgeCheckKind.BeforeBirth => "before_birth",
      FaceAgeCheckKind.AfterDeath => "after_death",
      FaceAgeCheckKind.AgeMismatch => "age_mismatch",
      _ => null,
    };
    if (reason is null)
    {
      return null;
    }

    var json = new JsonObject
    {
      ["reason"] = reason,
    };
    if (check.ExpectedAge is { } expectedAge && double.IsFinite(expectedAge))
    {
      json["expectedAge"] = Math.Round(expectedAge, 1);
    }

    if (check.EstimatedAge is { } estimatedAge && float.IsFinite(estimatedAge))
    {
      json["estimatedAge"] = Math.Round(estimatedAge, 1);
    }

    if (check.EstimatedSd is { } estimatedSd && float.IsFinite(estimatedSd))
    {
      json["estimatedSd"] = Math.Round(estimatedSd, 1);
    }

    json["reliableTime"] = check.ReliableTime;
    return json;
  }

  private static string OwnerBy(FaceOwnerSource source) => source switch
  {
    FaceOwnerSource.User => "user",
    FaceOwnerSource.Metadata => "metadata",
    _ => "auto",
  };

  private static JsonArray Box(double x, double y, double w, double h) => new(Round(x), Round(y), Round(w), Round(h));

  private static JsonNode Round(double value) => JsonValue.Create(Math.Round(value, 4))!;

  private sealed record ItemFace(string Id, string Source, string State, FaceBox Box, int? Px, double? Score, string? OwnerPersonId, string? OwnerBy, JsonObject? Answer, JsonObject? Attributes, JsonObject? Expression, string Kind = FaceSchema.KindPerson, string? Species = null);

  internal sealed record EstimatedBirthYear(int Year, int Sd, int SampleCount);

  internal static string EstimateBirthYearSql(
      bool hasTimeIntent,
      bool hasReadings,
      bool hasProfiles,
      bool hasScanIntent,
      bool hasScanRejections)
  {
    var eligibleWhere = ClearItemSql.EligibleDatedPhotoWhere(hasTimeIntent, hasReadings, hasProfiles, hasScanIntent, hasScanRejections);
    return $"""
        SELECT f.minnex_item_id, a.model, a.age_est, a.age_sd, a.eyewear, a.eyewear_p,
               COALESCE(f.px, 0), COALESCE(f.sharpness, 0), f.yaw,
               m.captured_at, m.captured_at_precision,
               {(hasTimeIntent ? "t.kind, t.local_datetime, t.date, t.precision, t.year, t.month" : "NULL, NULL, NULL, NULL, NULL, NULL")},
               p.died
        FROM face_people AS fp INDEXED BY idx_face_people_owner
        CROSS JOIN faces AS f ON f.id = fp.face_id AND f.state = 'current' AND f.kind = 'person'
        CROSS JOIN face_attributes AS a ON a.face_id = f.id AND a.age_est IS NOT NULL AND a.age_sd IS NOT NULL
        CROSS JOIN minnex_items AS m ON m.id = f.minnex_item_id AND m.state = 'active'
        LEFT JOIN persons AS p ON p.id = fp.owner_person_id
        {(hasTimeIntent ? "LEFT JOIN item_capture_time_intent AS t ON t.minnex_item_id = m.id" : string.Empty)}
        {(hasReadings ? "LEFT JOIN image_readings AS ir ON ir.minnex_item_id = m.id" : string.Empty)}
        {(hasProfiles ? "LEFT JOIN capture_profiles AS cp ON cp.revision_id = m.shown_revision_id" : string.Empty)}
        {(hasScanIntent ? "LEFT JOIN item_scan_intent AS si ON si.minnex_item_id = m.id" : string.Empty)}
        {(hasScanRejections ? "LEFT JOIN item_scan_rejections AS sr ON sr.minnex_item_id = m.id" : string.Empty)}
        WHERE fp.owner_person_id = $personId
          AND {eligibleWhere}
          AND {ClearItemSql.LifespanBoundsWhere("p", hasTimeIntent)}
        ORDER BY fp.face_id DESC
        LIMIT 400;
        """;
  }

  private static EstimatedBirthYear? EstimateBirthYear(
      SqliteConnection connection,
      PeopleGeneration generation,
      PeopleViews view,
      int personOrdinal,
      string personId)
  {
    if (!TableExists(connection, "face_attributes") || !TableExists(connection, "face_people"))
    {
      return null;
    }

    var hasTimeIntent = TableExists(connection, "item_capture_time_intent");
    var hasReadings = TableExists(connection, "image_readings");
    var hasProfiles = TableExists(connection, "capture_profiles");
    var hasScanIntent = TableExists(connection, "item_scan_intent");
    var hasScanRejections = TableExists(connection, "item_scan_rejections");

    var samples = new List<(double ImpliedBorn, double Weight, double Sd)>();
    using var command = connection.CreateCommand();
    command.CommandText = EstimateBirthYearSql(hasTimeIntent, hasReadings, hasProfiles, hasScanIntent, hasScanRejections);
    command.Parameters.AddWithValue("$personId", personId);

    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var itemId = reader.GetString(0);
      if (generation.ItemOrdinal(itemId) is not (var ord and >= 0) || view.IsVeiledFor(generation, ord, personOrdinal))
      {
        continue;
      }

      var model = reader.IsDBNull(1) ? null : reader.GetString(1);
      if (!EmpiricalAgeCalibration.IsTier2AgeModel(model))
      {
        continue;
      }

      var ageEst = reader.GetDouble(2);
      var ageSd = reader.GetDouble(3);
      if (!double.IsFinite(ageEst) || ageEst < 0.0 || !double.IsFinite(ageSd) || ageSd <= 0.0)
      {
        continue;
      }

      var capFrac = EmpiricalAgeCalibration.ResolveDatedYear(
          reader.IsDBNull(9) ? null : reader.GetString(9),
          reader.IsDBNull(10) ? null : reader.GetString(10),
          reader.IsDBNull(11) ? null : reader.GetString(11),
          reader.IsDBNull(12) ? null : reader.GetString(12),
          reader.IsDBNull(13) ? null : reader.GetString(13),
          reader.IsDBNull(14) ? null : reader.GetString(14),
          reader.IsDBNull(15) ? null : reader.GetInt32(15),
          reader.IsDBNull(16) ? null : reader.GetInt32(16));
      if (capFrac is not { } capYear)
      {
        continue;
      }

      LifeDate? died = !reader.IsDBNull(17) && LifeDate.TryParse(reader.GetString(17), out var parsedDied)
          ? parsedDied
          : null;
      if (!EmpiricalAgeCalibration.IsWithinLifespan(capYear, null, died))
      {
        continue;
      }

      var px = reader.GetInt32(6);
      var sharpness = reader.GetInt32(7);
      double? yaw = reader.IsDBNull(8) ? null : reader.GetDouble(8);
      var eyewear = reader.IsDBNull(4) ? null : reader.GetString(4);
      var eyewearP = reader.IsDBNull(5) ? 0.0 : reader.GetDouble(5);
      var pxWeight = px <= 0 ? 1.0 : Math.Clamp((px - 20.0) / 76.0, 0.25, 1.0);
      var sharpWeight = sharpness <= 0 ? 1.0 : Math.Clamp(sharpness / 100.0, 0.35, 1.0);
      var absYaw = Math.Abs(yaw ?? 0.0);
      var yawWeight = absYaw <= People.FaceQuality.GoodMaximumYaw
          ? 1.0
          : Math.Clamp(1.0 - (((absYaw - People.FaceQuality.GoodMaximumYaw) / 0.55) * 0.75), 0.25, 1.0);
      var eyewearWeight = string.Equals(eyewear, "sunglasses", StringComparison.OrdinalIgnoreCase) && eyewearP >= 0.4 ? 0.35 : 1.0;
      var quality = pxWeight * sharpWeight * yawWeight * eyewearWeight;
      var effSd = Math.Max(ageSd, 0.5);
      var weight = quality / (effSd * effSd);
      if (weight > 0.0)
      {
        samples.Add((capYear - ageEst, weight, effSd));
      }
    }

    return ComputeRobustBirthYear(samples, DateTime.UtcNow.Year);
  }

  /// <summary>Huber-robust inverse-variance weighted birth-year estimator from dated Tier 2 faces.</summary>
  internal static EstimatedBirthYear? ComputeRobustBirthYear(IReadOnlyList<(double ImpliedBorn, double Weight, double Sd)> samples, int currentYear)
  {
    if (samples.Count < 3)
    {
      return null;
    }

    // Weighted median initialization so a few outliers never bias the starting point.
    var sorted = samples.OrderBy(s => s.ImpliedBorn).ToArray();
    var totalW = sorted.Sum(s => s.Weight);
    if (!(totalW > 0.0))
    {
      return null;
    }

    var halfW = totalW * 0.5;
    var cumW = 0.0;
    var mu = sorted[sorted.Length / 2].ImpliedBorn;
    foreach (var s in sorted)
    {
      cumW += s.Weight;
      if (cumW >= halfW)
      {
        mu = s.ImpliedBorn;
        break;
      }
    }

    // Scale from MAD (floor 2.0 yrs) and 3 Huber IRLS steps.
    var absDevs = sorted.Select(s => Math.Abs(s.ImpliedBorn - mu)).OrderBy(v => v).ToArray();
    var mad = absDevs[absDevs.Length / 2] * 1.4826;
    var huberK = Math.Max(2.5, 2.0 * mad);
    for (var iter = 0; iter < 3; iter++)
    {
      var num = 0.0;
      var den = 0.0;
      foreach (var s in sorted)
      {
        var r = Math.Abs(s.ImpliedBorn - mu);
        var h = r <= huberK ? 1.0 : huberK / r;
        var w = s.Weight * h;
        num += w * s.ImpliedBorn;
        den += w;
      }

      if (den > 0.0)
      {
        mu = num / den;
      }
    }

    var sumEffW = 0.0;
    var weightedResSq = 0.0;
    var sumBaseW = 0.0;
    foreach (var s in sorted)
    {
      var r = Math.Abs(s.ImpliedBorn - mu);
      var h = r <= huberK ? 1.0 : huberK / r;
      var w = s.Weight * h;
      sumEffW += w;
      weightedResSq += w * r * r;
      sumBaseW += w;
    }

    if (!(sumEffW > 0.0))
    {
      return null;
    }

    var invVar = 1.0 / sumEffW;
    var empiricalVar = sumBaseW > 0.0 ? (weightedResSq / sumBaseW) / Math.Max(1, sorted.Length - 1) : 0.0;
    var sd = Math.Sqrt(Math.Max(invVar, empiricalVar));
    var year = (int)Math.Round(mu, MidpointRounding.AwayFromZero);
    if (year < 1850 || year > currentYear || !double.IsFinite(sd) || sd > 8.0)
    {
      return null;
    }

    return new EstimatedBirthYear(year, Math.Max(1, (int)Math.Round(sd, MidpointRounding.AwayFromZero)), sorted.Length);
  }

  private static bool TableExists(SqliteConnection connection, string table)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name);";
    command.Parameters.AddWithValue("$name", table);
    return command.ExecuteScalar() is long found && found == 1;
  }

  private static List<ItemFace> ReadItemFaces(SqliteConnection connection, string minnexItemId)
  {
    var expressionsRead = ExpressionsRead(connection, minnexItemId);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT f.id, f.detection_source, f.state, f.box_x, f.box_y, f.box_w, f.box_h, f.px, f.score,
               p.owner_person_id, p.owner_by, a.answer, a.person_id, a.ask_again,
               t.model, t.expression, t.expression_p, t.age, t.age_p, t.eyewear, t.eyewear_p,
               COALESCE(f.pixel_scale, 1), e.state, e.model, e.blink_left, e.blink_right, e.smile, e.sideways, e.up, e.turn, e.tilt,
               f.kind, f.species, t.age_est, t.age_sd
        FROM faces AS f
        LEFT JOIN face_people AS p ON p.face_id = f.id
        LEFT JOIN face_answers AS a ON a.face_id = f.id
        LEFT JOIN face_attributes AS t ON t.face_id = f.id
        LEFT JOIN face_expressions AS e ON e.face_id = f.id
        WHERE (f.minnex_item_id = $id OR f.minnex_item_id IN (SELECT alias_id FROM minnex_item_aliases WHERE minnex_item_id = $id))
          AND (f.state = 'current' OR a.answer = 'person')
        ORDER BY f.ordinal;
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    var faces = new List<ItemFace>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var answer = reader.IsDBNull(11) && reader.IsDBNull(13)
          ? null
          : new JsonObject
          {
            ["answer"] = reader.IsDBNull(11) ? null : reader.GetString(11),
            ["personId"] = reader.IsDBNull(12) ? null : reader.GetString(12),
            ["askAgain"] = !reader.IsDBNull(13) && reader.GetInt64(13) == 1,
          };
      JsonObject? attributes = null;
      if (!reader.IsDBNull(14))
      {
        var attrModel = reader.GetString(14);
        var ageObj = new JsonObject { ["value"] = reader.GetString(17), ["p"] = Round(reader.GetDouble(18)) };
        if (!reader.IsDBNull(33))
        {
          var est = reader.GetDouble(33);
          if (double.IsFinite(est))
          {
            ageObj["est"] = Math.Round(est, 2);
          }
        }

        if (!reader.IsDBNull(34))
        {
          var sd = reader.GetDouble(34);
          if (double.IsFinite(sd))
          {
            ageObj["sd"] = Math.Round(sd, 2);
          }
        }

        if (EmpiricalAgeCalibration.IsTier2AgeModel(attrModel))
        {
          ageObj["tier2"] = true;
        }

        attributes = new JsonObject
        {
          ["model"] = attrModel,
          ["expression"] = new JsonObject { ["value"] = reader.GetString(15), ["p"] = Round(reader.GetDouble(16)) },
          ["age"] = ageObj,
          ["eyewear"] = new JsonObject { ["value"] = reader.GetString(19), ["p"] = Round(reader.GetDouble(20)) },
        };
      }
      var owner = reader.IsDBNull(9) ? null : reader.GetString(9);
      if (owner is null && !reader.IsDBNull(11) && reader.GetString(11) == "person" && !reader.IsDBNull(12))
      {
        owner = reader.GetString(12);
      }

      faces.Add(new ItemFace(
          reader.GetString(0),
          reader.GetString(1),
          reader.GetString(2),
          new FaceBox(reader.GetDouble(3), reader.GetDouble(4), reader.GetDouble(5), reader.GetDouble(6)),
          reader.IsDBNull(7) ? null : reader.GetInt32(7),
          reader.IsDBNull(8) ? null : reader.GetDouble(8),
          owner,
          reader.IsDBNull(10) ? (owner is null ? null : "user") : reader.GetString(10),
          answer,
          attributes,
          reader.GetString(31) == FaceSchema.KindAnimal ? null : ExpressionJson(reader, expressionsRead),
          reader.GetString(31),
          reader.IsDBNull(32) ? null : reader.GetString(32)));
    }

    return faces;
  }

  /// <summary>
  /// The expression reading of a face the reading stage reads (a current detected face of 40 px or more): read with
  /// its seven values and what they mean, not fitted (turned away or hidden), or not processed yet. Null for faces
  /// that get no reading.
  /// </summary>
  private static JsonObject? ExpressionJson(SqliteDataReader reader, bool expressionsRead)
  {
    if (reader.GetString(1) != FaceSchema.DetectionSourceAuto || reader.GetString(2) != FaceSchema.StateCurrent || reader.IsDBNull(7)
        || reader.GetInt32(7) < FaceAttributeReader.MinimumPixels * reader.GetDouble(21))
    {
      return null;
    }

    if (!expressionsRead || reader.IsDBNull(22))
    {
      return new JsonObject { ["state"] = "not_processed" };
    }

    if (reader.GetString(22) != ReadFacesStageExecutor.FaceRead)
    {
      return new JsonObject { ["state"] = ReadFacesStageExecutor.FaceNotFitted, ["model"] = reader.GetString(23) };
    }

    var reading = new ExpressionReading(reader.GetInt32(24), reader.GetInt32(25), reader.GetInt32(26), reader.GetInt32(27), reader.GetInt32(28), reader.GetInt32(29), reader.GetInt32(30));
    var look = ExpressionLook.From(reading);
    return new JsonObject
    {
      ["state"] = ReadFacesStageExecutor.FaceRead,
      ["model"] = reader.GetString(23),
      ["blinkLeft"] = reading.BlinkLeft,
      ["blinkRight"] = reading.BlinkRight,
      ["smile"] = reading.Smile,
      ["sideways"] = reading.Sideways,
      ["up"] = reading.Up,
      ["turn"] = reading.Turn,
      ["tilt"] = reading.Tilt,
      ["eyesClosed"] = look.Closed,
      ["smiling"] = look.Smiling,
      ["atCamera"] = look.AtCamera,
    };
  }

  /// <summary>Whether the reading stage read the expressions of the faces of the minnex item's current detection.</summary>
  private static bool ExpressionsRead(SqliteConnection connection, string minnexItemId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT EXISTS (
            SELECT 1 FROM face_readings AS r JOIN face_detections AS d ON d.minnex_item_id = r.minnex_item_id
            WHERE r.minnex_item_id = $id AND r.detected_at IS d.detected_at AND r.expression_state = $read);
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    command.Parameters.AddWithValue("$read", ReadFacesStageExecutor.ExpressionRead);
    return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 1;
  }

  /// <summary>Whether a minnex item is still in the library: not removed, and not taken out by an undone import.</summary>
  private static bool IsActiveItem(SqliteConnection connection, string minnexItemId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM minnex_items WHERE id = $id AND state = 'active');";
    command.Parameters.AddWithValue("$id", minnexItemId);
    return command.ExecuteScalar() is long found && found == 1;
  }

  /// <summary>The quarter turns the user gave the file copy that shows a minnex item.</summary>
  public static int QuarterTurns(SqliteConnection connection, string minnexItemId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT COALESCE(i.quarter_turns, 0) FROM minnex_items AS m
        LEFT JOIN file_copy_revisions AS r ON r.id = m.shown_revision_id
        LEFT JOIN file_copy_intent AS i ON i.file_copy_id = COALESCE(r.file_copy_id, m.canonical_file_copy_id)
        WHERE m.id = $id;
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    return command.ExecuteScalar() is long turns ? (int)turns : 0;
  }

  /// <summary>The detection state of a minnex item: detected, no faces, failed, no input, or not run yet.</summary>
  public static JsonObject ReadDetection(SqliteConnection connection, string minnexItemId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT state, face_count, detector_model, embedding_model, revision_id, error, detected_at FROM face_detections WHERE minnex_item_id = $id;";
    command.Parameters.AddWithValue("$id", minnexItemId);
    using var reader = command.ExecuteReader();
    return reader.Read()
        ? new JsonObject
        {
          ["state"] = reader.GetString(0),
          ["faceCount"] = reader.GetInt32(1),
          ["detectorModel"] = reader.IsDBNull(2) ? null : reader.GetString(2),
          ["embeddingModel"] = reader.IsDBNull(3) ? null : reader.GetString(3),
          ["revisionId"] = reader.IsDBNull(4) ? null : reader.GetString(4),
          ["error"] = reader.IsDBNull(5) ? null : reader.GetString(5),
          ["detectedAt"] = reader.GetString(6),
        }
        : new JsonObject { ["state"] = "not_run" };
  }

  /// <summary>The reading state of a minnex item's faces: attributes read or why not, and whether the landmarker read their expressions or is not enabled.</summary>
  public static JsonObject ReadReadings(SqliteConnection connection, string minnexItemId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT attributes_state, attributes_model, expression_state, error, read_at FROM face_readings WHERE minnex_item_id = $id;";
    command.Parameters.AddWithValue("$id", minnexItemId);
    using var reader = command.ExecuteReader();
    return reader.Read()
        ? new JsonObject
        {
          ["attributes"] = reader.GetString(0),
          ["attributesModel"] = reader.IsDBNull(1) ? null : reader.GetString(1),
          ["expression"] = reader.GetString(2),
          ["error"] = reader.IsDBNull(3) ? null : reader.GetString(3),
          ["readAt"] = reader.GetString(4),
        }
        : new JsonObject { ["attributes"] = "not_run", ["expression"] = ReadFacesStageExecutor.ExpressionNotEnabled };
  }

  /// <summary>Minnex items with their own position (the user's place, else their GPS), capture time, pick score, and photo-like flag.</summary>
  private static List<(string Id, double Latitude, double Longitude, DateTime Time, double PickScore, bool PhotoLike)> ReadLocatedItems(SqliteConnection connection)
  {
    var hasPickScores = TableExists(connection, "pick_scores");
    var hasReadings = TableExists(connection, "image_readings");
    using var command = connection.CreateCommand();
    // A rough sort's area is no position, and its date yields to a time of the photo's own (OwnEvidence).
    command.CommandText = $"""
        SELECT m.id, COALESCE(p.latitude, m.latitude), COALESCE(p.longitude, m.longitude), COALESCE(t.local_datetime, m.captured_at), m.captured_at_precision, t.kind,
               {(hasPickScores ? "ps.pick_score" : "NULL")},
               {(hasReadings ? "ir.content_type" : "NULL")}
        FROM minnex_items AS m
        LEFT JOIN item_place_intent AS p ON p.minnex_item_id = m.id AND {OwnEvidence.Spot("p")}
        LEFT JOIN item_capture_time_intent AS t ON t.minnex_item_id = m.id AND {OwnEvidence.TimeApplies("t", "m.id")}
        {(hasPickScores ? "LEFT JOIN pick_scores AS ps ON ps.minnex_item_id = m.id" : string.Empty)}
        {(hasReadings ? "LEFT JOIN image_readings AS ir ON ir.minnex_item_id = m.id" : string.Empty)}
        WHERE {ShownItems.Where("m.id")}
          AND COALESCE(p.latitude, m.latitude) IS NOT NULL AND COALESCE(p.longitude, m.longitude) IS NOT NULL;
        """;
    var items = new List<(string, double, double, DateTime, double, bool)>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var timed = reader.IsDBNull(5) ? !reader.IsDBNull(4) && reader.GetString(4) == "datetime" : reader.GetString(5) == "datetime";
      if (timed && !reader.IsDBNull(3) && PeopleInputs.ParseLocal(reader.GetString(3)) is { } time)
      {
        var pickScore = reader.IsDBNull(6) ? PickScores.WithoutReadings : reader.GetDouble(6);
        var photoLike = reader.IsDBNull(7) || string.Equals(reader.GetString(7), ImageVocabulary.PhotoContentType, StringComparison.Ordinal);
        items.Add((reader.GetString(0), reader.GetDouble(1), reader.GetDouble(2), time, pickScore, photoLike));
      }
    }

    return items;
  }

  private static List<PlaceCircle> ReadCircles(SqliteConnection connection, string sql)
  {
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    var circles = new List<PlaceCircle>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      circles.Add(new PlaceCircle(reader.GetDouble(0), reader.GetDouble(1), reader.GetDouble(2)));
    }

    return circles;
  }
}

/// <summary>
/// An answer of library-wide work, kept by a key that says what it was worked out from. When the part of the key that
/// the user's own changes move (<c>wait</c>) moved, the answer is worked out before answering; when only the rest
/// moved, the answer kept is given at once while a new one is worked out in the background, at most once per pause.
/// One computation runs at a time: requests that need a newer answer wait for the one running and then, when the key
/// moved meanwhile, for one more.
/// </summary>
internal sealed class KeptAnswer<T>
    where T : class
{
  private readonly object gate = new();
  private readonly TimeSpan pause;
  private readonly TimeSpan askedFor;
  private (string Key, string Wait, T Value, long Order)? held;
  private (string Key, string Wait, Task<T> Task, long Order)? running;
  private long started;
  private long lastAsked;
  private long order;
  private int computations;

  /// <param name="pause">How long at least lies between two computations started in the background.</param>
  /// <param name="askedFor">How long after the last request the answer is still worked out ahead.</param>
  public KeptAnswer(TimeSpan pause, TimeSpan? askedFor = null)
  {
    this.pause = pause;
    this.askedFor = askedFor ?? TimeSpan.FromMinutes(5);
  }

  /// <summary>Whether the answer was asked for lately: only then is it worked out ahead.</summary>
  public bool Asked
  {
    get
    {
      lock (gate)
      {
        return lastAsked != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(lastAsked) < askedFor;
      }
    }
  }

  /// <summary>How many times the answer was worked out.</summary>
  public int Computations => Volatile.Read(ref computations);

  public T Get(string key, string wait, Func<T> compute)
  {
    while (true)
    {
      Task<T> task;
      bool fit;
      lock (gate)
      {
        lastAsked = System.Diagnostics.Stopwatch.GetTimestamp();
        if (held is { } kept && (kept.Key == key || kept.Wait == wait))
        {
          if (kept.Key != key)
          {
            StartWhenDue(key, wait, compute);
          }

          return kept.Value;
        }

        if (running is { } now)
        {
          task = now.Task;
          fit = now.Wait == wait;
        }
        else
        {
          task = Start(key, wait, compute);
          fit = true;
        }
      }

      // An answer worked out for the same changes of the user is fit to give; one worked out before them is waited
      // for, and then the answer is looked for again.
      if (fit)
      {
        return task.GetAwaiter().GetResult();
      }

      try
      {
        task.GetAwaiter().GetResult();
      }
      catch (Exception) when (!task.IsCompletedSuccessfully)
      {
        // The next computation is this request's own.
      }
    }
  }

  /// <summary>Starts working out a new answer in the background when the key moved and none is being worked out.</summary>
  public void Refresh(string key, string wait, Func<T> compute)
  {
    lock (gate)
    {
      if (running is not null || held is { } kept && kept.Key == key)
      {
        return;
      }

      if (held is { } stale && stale.Wait == wait)
      {
        StartWhenDue(key, wait, compute);
      }
      else
      {
        Start(key, wait, compute);
      }
    }
  }

  private void StartWhenDue(string key, string wait, Func<T> compute)
  {
    if (running is null && System.Diagnostics.Stopwatch.GetElapsedTime(started) >= pause)
    {
      Start(key, wait, compute);
    }
  }

  private Task<T> Start(string key, string wait, Func<T> compute)
  {
    started = System.Diagnostics.Stopwatch.GetTimestamp();
    var mine = ++order;
    Interlocked.Increment(ref computations);

    // What the computation leaves is settled before its task completes, so a request that waited for it finds it.
    var task = Task.Run(() =>
    {
      using var _ = PipelineSqlite.BeginBackgroundScope();
      try
      {
        var value = compute();
        lock (gate)
        {
          running = null;
          if (held is not { } kept || kept.Order < mine)
          {
            held = (key, wait, value, mine);
          }
        }

        return value;
      }
      catch
      {
        lock (gate)
        {
          running = null;
        }

        throw;
      }
    });
    running = (key, wait, task, mine);
    return task;
  }
}
