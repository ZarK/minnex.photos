namespace Minnex.Photos.Sidecar.People;

/// <summary>
/// Learns who each face is from the faces, their nearest faces and the user's face intent: owners, the people in
/// each minnex item, average faces, suggestions, look-alike set-asides, unknown groups and automatic names.
/// The faces are in learning sets (<see cref="FaceSetKind"/>: people, cats, dogs), each learnt by the same code with
/// the thresholds of its <see cref="FaceLearningSet"/>; a face's nearest faces are of its own set, and it is only ever
/// named or suggested as someone of its kind (a pet of any species for an animal's face). The sets share the minnex
/// items, so the people in a minnex item are the persons and pets of every set.
/// A full pass computes everything; after an answer, <see cref="Relearn"/> updates only the faces the answer can
/// affect. Face, minnex item and person numbers are dense ordinals the caller maps to ids.
/// Answers, <see cref="Relearn"/> and automatic naming run on one thread. A regrouping may run on another: it reads
/// the free faces and the kept-apart pairs when it starts, and every relearning starts a new learning pass, so a
/// regrouping still running when an answer arrives is dropped.
/// </summary>
public sealed class FaceLearningSession
{
  public const int LookAlikeMinimumPx = 32;
  public const int SuggestionMinimumPx = 36;

  /// <summary>Two faces of one minnex item overlapping this much (intersection over union) are one face found in two file copies.</summary>
  public const float SameFaceOverlap = 0.5f;

  public const float SuggestionMargin = 0.05f;
  public const float LookAlikeAboveLink = 0.02f;
  public const float LookAlikeMargin = 0.05f;
  public const int EstablishedReferenceCount = 5;
  public const int MinimumTrustedNeighbours = 2;
  public const int EscapeHatchMinimumNeighbours = 3;
  public const float EscapeHatchMinimumKnn = 0.52f;
  public const float EscapeHatchMinimumMargin = 0.08f;
  public const float EscapeHatchMinimumAverageLikeness = 0.36f;
  public const int StrangerClusterGuardCount = 4;

  private readonly List<LearningPerson> persons;
  private readonly List<HashSet<int>> ownedFaces;
  private readonly FaceReverseNeighbours reverse;
  private readonly int[] matchedRegion;
  private readonly byte[] trustedOwnerFace;
  private const byte TrustedUnknown = 0;
  private const byte TrustedNo = 1;
  private const byte TrustedYes = 2;
  private readonly Dictionary<int, AutomaticFaceName> automaticNames;

  // The persons who lost reference faces since their automatic names were last checked.
  private readonly HashSet<int> namesToCheck = [];
  private List<UnknownFaceGroup> groups = [];
  private readonly UnknownFaceGroup?[] groupOfFace;

  // A regrouping on another thread stores its groups only while its pass is current, and an answer trims the groups
  // only after such a store is complete.
  private readonly object groupsGate = new();

  public FaceLearningSession(
          FaceLearningFaces faces,
          FaceNeighbourTable neighbours,
          IReadOnlyList<FaceLearningItem> items,
          IEnumerable<LearningPerson> persons,
          IReadOnlyList<FaceItemNames> names,
          FaceIntentState intents,
          FaceCalibrationResult calibration,
          IReadOnlyDictionary<int, AutomaticFaceName>? automaticNames = null,
          IReadOnlyList<FaceLearningSet>? sets = null)
  {
    if (neighbours.FaceCount != faces.Count)
    {
      throw new ArgumentException("The neighbour table must cover every face.", nameof(neighbours));
    }

    if (names.Count != items.Count)
    {
      throw new ArgumentException("Every minnex item needs its names, empty or not.", nameof(names));
    }

    Faces = faces;
    Neighbours = neighbours;
    itemArray = items as FaceLearningItem[] ?? [.. items];
    Items = itemArray;
    Names = names;
    Intents = intents;
    Calibration = calibration;
    Sets = sets ?? FaceLearningSets.All(calibration);
    this.persons = [.. persons];
    ownedFaces = new List<HashSet<int>>(this.persons.Count);
    for (var p = 0; p < this.persons.Count; p++)
    {
      ownedFaces.Add([]);
    }

    this.automaticNames = automaticNames is null ? [] : new Dictionary<int, AutomaticFaceName>(automaticNames);
    reverse = neighbours.BuildReverse();
    ItemFaces = faces.BuildItemIndex(items.Count);
    matchedRegion = faces.Boxes is null ? Filled(faces.Count, -1) : FaceOwnership.MatchRegions(faces, ItemFaces, names, this.persons);
    SharpnessFloor = FaceQuality.SharpnessFloor(faces);

    groupOfFace = new UnknownFaceGroup?[faces.Count];
    Owner = new int[faces.Count];
    OwnerSource = new FaceOwnerSource[faces.Count];
    trustedOwnerFace = new byte[faces.Count];
    SuggestionPerson = Filled(faces.Count, -1);
    SuggestionScore = new float[faces.Count];
    LookAlikeScore = Filled(faces.Count, float.NaN);
    ItemPeople = new PersonPresence[items.Count][];
    for (var face = 0; face < faces.Count; face++)
    {
      var (owner, ownerSource) = ResolveOwner(face);
      Owner[face] = owner;
      OwnerSource[face] = ownerSource;
      if (owner >= 0)
      {
        ownedFaces[owner].Add(face);
      }
    }

    Parallel.For(0, items.Count, item => ItemPeople[item] = ResolveItemPeople(item));
    Averages = PersonAverageFaces.Build(faces.Embeddings, this.persons.Count, Owner, OwnerSource);
    Averages.Settle();
  }

  public FaceLearningFaces Faces { get; }

  public FaceNeighbourTable Neighbours { get; }

  public IReadOnlyList<FaceLearningItem> Items { get; }

  private readonly FaceLearningItem[] itemArray;

  /// <summary>Marks a minnex item as a collage, or a plain photo again. Its faces need learning again after it.</summary>
  public void SetSurface(int item, CaptureSurface surface) => itemArray[item] = itemArray[item] with { Surface = surface };

  /// <summary>Updates the capture time, second and surface of a minnex item. Its faces need learning again after it.</summary>
  public void SetItemFacts(int item, DateTime? captureTime, long? captureSecond, CaptureSurface surface) =>
      itemArray[item] = itemArray[item] with { CaptureTime = captureTime, CaptureSecond = captureSecond, Surface = surface };

  public IReadOnlyList<FaceItemNames> Names { get; }

  public FaceIntentState Intents { get; }

  /// <summary>The calibration of the face model: the person set's link and average.</summary>
  public FaceCalibrationResult Calibration { get; }

  /// <summary>The learning sets, by <see cref="FaceSetKind"/>.</summary>
  public IReadOnlyList<FaceLearningSet> Sets { get; }

  /// <summary>The learning set of a face.</summary>
  public FaceLearningSet SetOf(int face) => Sets[(int)Faces.SetOf(face)];

  /// <summary>Whether a person can own a face: active, and of the face's learning set.</summary>
  public bool Fits(int person, int face) => person >= 0 && person < persons.Count && persons[person].Fits(Faces.SetOf(face));

  public FaceItemIndex ItemFaces { get; }

  public IReadOnlyList<LearningPerson> Persons => persons;

  /// <summary>The 25th percentile of face sharpness: a face must reach it to start a group.</summary>
  public float SharpnessFloor { get; }

  public int[] Owner { get; }

  public FaceOwnerSource[] OwnerSource { get; }

  /// <summary>Per minnex item: the persons in it, each with or without a face of theirs.</summary>
  public PersonPresence[][] ItemPeople { get; }

  public PersonAverageFaces Averages { get; }

  public int[] SuggestionPerson { get; }

  public float[] SuggestionScore { get; }

  /// <summary>Per face: the mean of its three most alike set-aside faces when it was set aside for looking like them, else NaN.</summary>
  public float[] LookAlikeScore { get; }

  public IReadOnlyList<UnknownFaceGroup> Groups => groups;

  public IReadOnlyDictionary<int, AutomaticFaceName> AutomaticNames => automaticNames;

  /// <summary>
  /// The persons who lost reference faces (an answer moved away from them, a merge was undone) since their automatic
  /// names were last checked: names given with references a person no longer has may no longer hold.
  /// </summary>
  public IReadOnlyCollection<int> PersonsToCheck => namesToCheck;

  private int learningPass;

  /// <summary>The number of the latest learning pass; a pass that finds a newer one started drops its results.</summary>
  public int LearningPass => Volatile.Read(ref learningPass);

  public int StartPass() => Interlocked.Increment(ref learningPass);

  public bool IsLookAlikeSetAside(int face) => !float.IsNaN(LookAlikeScore[face]);

  /// <summary>
  /// A free face has no owner, is not "not a face", and is not set aside, by the user or for looking like a face the
  /// user set aside. A face taken away from a person (answer Nobody) is free again.
  /// </summary>
  public bool IsFree(int face) => IsFreeOfAnswers(face) && !IsLookAlikeSetAside(face);

  public bool IsReference(int face) => Owner[face] >= 0 && PersonAverageFaces.IsReference(OwnerSource[face]);

  public bool IsPresent(int item, int person)
  {
    foreach (var presence in ItemPeople[item])
    {
      if (presence.Person == person)
      {
        return true;
      }
    }

    return false;
  }

  public bool IsFaced(int item, int person)
  {
    foreach (var presence in ItemPeople[item])
    {
      if (presence.Person == person && presence.Faced)
      {
        return true;
      }
    }

    return false;
  }

  /// <summary>Adds a person created after the session started (for example from a name field).</summary>
  public int AddPerson(LearningPerson person)
  {
    persons.Add(person);
    ownedFaces.Add([]);
    return persons.Count - 1;
  }

  /// <summary>
  /// Changes a person's record (life dates, merged or removed). Their faces' owners and the people in their minnex
  /// items change with it, as they do after answers, also in minnex items that only tag them or hold a face region
  /// or drawn face of theirs.
  /// </summary>
  public RelearnResult UpdatePerson(int person, LearningPerson value)
  {
    persons[person] = value;
    var faces = new List<int>();
    for (var face = 0; face < Owner.Length; face++)
    {
      if (Owner[face] == person || Intents.AnswerPerson[face] == person || MetadataPersonOf(face) == person
              || (automaticNames.TryGetValue(face, out var name) && name.Person == person))
      {
        faces.Add(face);
      }
    }

    var named = new List<int>();
    for (var item = 0; item < Names.Count; item++)
    {
      if (Names[item].Mentions(person))
      {
        named.Add(item);
      }
    }

    return Relearn(faces, named);
  }

  /// <summary>
  /// Turns automatic naming on or off. While it is off every automatic name is ignored (its faces are free again and
  /// no new ones are made); turned on again, the names count again.
  /// </summary>
  public RelearnResult SetAutomaticNaming(bool on)
  {
    Intents.AutomaticNaming = on;
    return Relearn([.. automaticNames.Keys]);
  }

  /// <summary>Computes the suggestion and look-alike set-aside of every face.</summary>
  public void SuggestAll()
  {
    Parallel.For(0, Faces.Count, Suggest);
  }

  /// <summary>
  /// Updates what answers changed, before the sheet shows its next state: the owners of the answered faces, the
  /// people in their minnex items, the average faces of the persons they left or joined, and the suggestions and
  /// look-alike set-asides of every face an answer can affect (the answered faces, the faces that hold them among
  /// their nearest faces, and the other faces of their minnex items). Unknown groups keep their shape without the
  /// faces that are no longer free or now have a suggestion; groups left with fewer than 2 faces go.
  /// Call it after writing the answers, rejections or "ask again" marks into the intent state; the naming setting
  /// changes through <see cref="SetAutomaticNaming"/>.
  /// </summary>
  public RelearnResult Relearn(IReadOnlyCollection<int> changedFaces) => Relearn(changedFaces, []);

  /// <summary>
  /// <see cref="Relearn(IReadOnlyCollection{int})"/> for faces whose answers changed and minnex items whose names
  /// changed: a face drawn by the user, or the person a drawn face names. Change the items' entries of the names
  /// list the session was made with first.
  /// </summary>
  public RelearnResult Relearn(IReadOnlyCollection<int> changedFaces, IEnumerable<int> changedItems)
  {
    StartPass();
    var items = new HashSet<int>(changedItems);
    var affected = new HashSet<int>();
    var changedPersons = new HashSet<int>();

    // The face regions of a minnex item whose names changed (a photo put with a pet names its animal) are matched
    // again, and its faces' owners follow.
    var resolve = new HashSet<int>(changedFaces);
    foreach (var item in items)
    {
      MatchRegionsOf(item);
      foreach (var face in ItemFaces.FacesOf(item))
      {
        resolve.Add(face);
      }
    }

    foreach (var face in resolve)
    {
      var (person, source) = ResolveOwner(face);
      var wasReference = IsReference(face);
      var oldPerson = Owner[face];
      if (oldPerson != person)
      {
        if (oldPerson >= 0 && oldPerson < ownedFaces.Count)
        {
          ownedFaces[oldPerson].Remove(face);
        }

        if (person >= 0 && person < ownedFaces.Count)
        {
          ownedFaces[person].Add(face);
        }
      }

      Owner[face] = person;
      OwnerSource[face] = source;
      var isReference = IsReference(face);
      if (wasReference && (!isReference || oldPerson != person))
      {
        Averages.Remove(oldPerson, face);
        changedPersons.Add(oldPerson);
        namesToCheck.Add(oldPerson);
      }

      if (isReference && (!wasReference || oldPerson != person))
      {
        Averages.Add(person, face);
        changedPersons.Add(person);
      }

      items.Add(Faces.Item[face]);
      affected.Add(face);
      foreach (var holder in reverse.HoldersOf(face))
      {
        affected.Add(holder);
      }
    }

    foreach (var item in items)
    {
      ItemPeople[item] = ResolveItemPeople(item);
      foreach (var face in ItemFaces.FacesOf(item))
      {
        affected.Add(face);
      }
    }

    Averages.Settle();
    RefreshTrustedOwnerFaces(resolve, changedPersons, affected);
    var list = affected.ToArray();
    if (list.Length > 2048)
    {
      Parallel.ForEach(list, Suggest);
    }
    else
    {
      foreach (var face in list)
      {
        Suggest(face);
      }
    }

    // Only the groups holding an affected face can lose faces.
    lock (groupsGate)
    {
      var replaced = new Dictionary<UnknownFaceGroup, UnknownFaceGroup?>(ReferenceEqualityComparer.Instance);
      foreach (var face in list)
      {
        if (groupOfFace[face] is { } group && !replaced.ContainsKey(group))
        {
          var trimmed = group.Keep(member => IsFree(member) && SuggestionPerson[member] < 0);
          if (!ReferenceEquals(trimmed, group))
          {
            replaced[group] = trimmed;
            foreach (var member in group.Faces)
            {
              groupOfFace[member] = null;
            }

            foreach (var member in trimmed?.Faces ?? [])
            {
              groupOfFace[member] = trimmed;
            }
          }
        }
      }

      if (replaced.Count > 0)
      {
        groups = [.. groups.Select(group => replaced.TryGetValue(group, out var trimmed) ? trimmed : group).OfType<UnknownFaceGroup>()];
      }
    }

    return new RelearnResult(list.Length, [.. changedPersons]) { Faces = list };
  }

  /// <summary>
  /// Forms the unknown groups again from scratch. With a pass number, the result is dropped when a newer pass has
  /// started by the time it is done (then null is returned).
  /// </summary>
  public IReadOnlyList<UnknownFaceGroup>? Regroup(int pass = 0)
  {
    var result = UnknownFaceGrouping.Run(this, pass == 0 ? () => false : () => pass != LearningPass);
    if (result is null)
    {
      return null;
    }

    lock (groupsGate)
    {
      // An answer that arrived after the last check has made these groups outdated.
      if (pass != 0 && pass != LearningPass)
      {
        return null;
      }

      List<UnknownFaceGroup> formed = [.. result];
      Array.Clear(groupOfFace);
      foreach (var group in formed)
      {
        foreach (var face in group.Faces)
        {
          groupOfFace[face] = group;
        }
      }

      groups = formed;
      return formed;
    }
  }

  /// <summary>Has the automatic names of these persons checked again before the next naming pass (see <see cref="ForgetNamesToCheck"/>).</summary>
  public void CheckNamesOf(IEnumerable<int> persons)
  {
    foreach (var person in persons)
    {
      if (person >= 0)
      {
        namesToCheck.Add(person);
      }
    }
  }

  /// <summary>
  /// Forgets the automatic names of the persons who lost reference faces since their names were last checked, so
  /// the naming pass that follows names those faces again from the references the persons have now. The rules are
  /// deterministic: a name that still holds comes back, and a name only the lost references gave (one made while
  /// another person was merged in) goes. Only these persons' names are touched. Run it on the learning thread right
  /// before a naming pass. Returns the persons checked, the names forgotten and the relearning of their faces (null
  /// when they had none). A pass that does not get to store its names puts them back with <see cref="RestoreNames"/>.
  /// </summary>
  public ForgottenNames ForgetNamesToCheck()
  {
    if (namesToCheck.Count == 0)
    {
      return new ForgottenNames([], new Dictionary<int, AutomaticFaceName>(), null);
    }

    int[] persons = [.. namesToCheck];
    namesToCheck.Clear();
    var names = new Dictionary<int, AutomaticFaceName>();
    foreach (var (face, name) in automaticNames)
    {
      if (Array.IndexOf(persons, name.Person) >= 0)
      {
        names[face] = name;
      }
    }

    if (names.Count == 0)
    {
      return new ForgottenNames(persons, names, null);
    }

    foreach (var face in names.Keys)
    {
      automaticNames.Remove(face);
    }

    return new ForgottenNames(persons, names, Relearn([.. names.Keys]));
  }

  /// <summary>
  /// Puts back names <see cref="ForgetNamesToCheck"/> forgot when the naming pass after it was overtaken by an answer,
  /// so nothing is written as gone that was only waiting to be named again. A face gets its name back while it is still
  /// open (no owner, no answer, no other automatic name, its person not already faced in the minnex item); the persons
  /// are checked again before the next naming pass. Returns the relearning of the faces named again (null when none).
  /// </summary>
  public RelearnResult? RestoreNames(ForgottenNames forgotten)
  {
    CheckNamesOf(forgotten.Persons);
    var faces = new List<int>();
    foreach (var (face, name) in forgotten.Names)
    {
      if (Owner[face] < 0
          && Intents.Answer[face] == FaceAnswer.NoAnswer
          && !automaticNames.ContainsKey(face)
          && !IsFaced(Faces.Item[face], name.Person))
      {
        automaticNames[face] = name;
        faces.Add(face);
      }
    }

    return faces.Count == 0 ? null : Relearn(faces);
  }

  /// <summary>
  /// Names faces automatically when every sign agrees, and stores the names unless a newer pass has started.
  /// Returns the names this pass gave.
  /// </summary>
  public IReadOnlyDictionary<int, AutomaticFaceName> NameAutomatically(int pass = 0) => StoreAutomaticNames(FindAutomaticNames(pass), pass);

  /// <summary>
  /// The names a pass of automatic naming finds, without storing them. It only reads, so it may run beside readers
  /// of the session; <see cref="StoreAutomaticNames"/> stores them on the learning thread.
  /// </summary>
  public IReadOnlyDictionary<int, AutomaticFaceName> FindAutomaticNames(int pass = 0) =>
          Intents.AutomaticNaming ? AutomaticFaceNaming.Run(this, pass) : new Dictionary<int, AutomaticFaceName>();

  /// <summary>Stores the names a pass found, unless a newer pass has started; returns the names stored.</summary>
  public IReadOnlyDictionary<int, AutomaticFaceName> StoreAutomaticNames(IReadOnlyDictionary<int, AutomaticFaceName> found, int pass = 0)
  {
    if (!Intents.AutomaticNaming || (pass != 0 && pass != LearningPass))
    {
      return new Dictionary<int, AutomaticFaceName>();
    }

    foreach (var (face, name) in found)
    {
      automaticNames[face] = name;
    }

    if (found.Count > 0)
    {
      Relearn([.. found.Keys]);
    }

    return found;
  }

  /// <summary>
  /// A full learning pass: suggestions and look-alike set-asides for every face, the unknown groups, then
  /// automatic names, after forgetting the names of persons who lost reference faces.
  /// </summary>
  public void Learn()
  {
    ForgetNamesToCheck();
    var pass = StartPass();
    SuggestAll();
    if (Regroup(pass) is not null)
    {
      NameAutomatically(pass);
    }
  }

  /// <summary>The metadata face region (its index in the minnex item's regions) this face is matched to, or −1.</summary>
  public int MatchedRegionOf(int face) => matchedRegion[face];

  /// <summary>Matches the face regions of one minnex item to its faces again, after its names changed.</summary>
  private void MatchRegionsOf(int item)
  {
    if (Faces.Boxes is null || item < 0 || item >= Names.Count)
    {
      return;
    }

    var faces = ItemFaces.FacesOf(item);
    foreach (var face in faces)
    {
      matchedRegion[face] = -1;
    }

    var one = new FaceItemNames[Names.Count];
    one[item] = Names[item];
    var matched = FaceOwnership.MatchRegions(Faces, ItemFaces, one, persons, item);
    foreach (var face in faces)
    {
      matchedRegion[face] = matched[face];
    }
  }

  /// <summary>The person a metadata face region names on this face, or −1.</summary>
  public int MetadataPersonOf(int face)
  {
    var region = matchedRegion[face];
    if (region < 0)
    {
      return -1;
    }

    var regions = Names[Faces.Item[face]].Regions;
    return regions is not null && region < regions.Length ? regions[region].Person : -1;
  }

  private bool IsFreeOfAnswers(int face) =>
          Owner[face] < 0 && Intents.Answer[face] is not (FaceAnswer.NotAFace or FaceAnswer.SetAside) && !IsCopyOfOwnedFace(face);

  /// <summary>
  /// Whether another face of the same minnex item has an owner and lies on this face (intersection over union of
  /// 0.5 or more): the same face found again in another file copy of the photo. It is that face, never someone else.
  /// </summary>
  public bool IsCopyOfOwnedFace(int face)
  {
    var boxes = Faces.Boxes;
    if (boxes is null)
    {
      return false;
    }

    var o = face * 4;
    foreach (var other in ItemFaces.FacesOf(Faces.Item[face]))
    {
      var p = other * 4;
      if (other != face && Owner[other] >= 0
          && FaceOwnership.IntersectionOverUnion(boxes[o], boxes[o + 1], boxes[o + 2], boxes[o + 3], boxes[p], boxes[p + 1], boxes[p + 2], boxes[p + 3]) >= SameFaceOverlap)
      {
        return true;
      }
    }

    return false;
  }

  private (int Person, FaceOwnerSource Source) ResolveOwner(int face) =>
          FaceOwnership.Resolve(
                  face,
                  Intents,
                  MetadataPersonOf(face),
                  automaticNames.TryGetValue(face, out var name) ? name : null,
                  persons,
                  Faces.SetOf(face));

  private PersonPresence[] ResolveItemPeople(int item) =>
          FaceOwnership.ResolveItemPeople(ItemFaces.FacesOf(item), Names[item], Owner, matchedRegion, persons);

  /// <summary>
  /// A face's suggestion and look-alike set-aside. In the person set a suggestion needs trusted neighbours, the
  /// person set's suggestion floor, a margin over the second person and nearest-face bound, lifespan and age sanity,
  /// no closer unassigned stranger cluster, and either an uncontested average-face match at or above
  /// <see cref="PersonFaceReview.GroupOwnerLikeness"/> (0.45) or the strict multi-age/baby escape hatch; in an animal
  /// set it needs the score the species is offered from, with no size floor.
  /// </summary>
  private void Suggest(int face)
  {
    SuggestionPerson[face] = -1;
    SuggestionScore[face] = 0;
    LookAlikeScore[face] = float.NaN;
    var set = SetOf(face);
    if (!IsFreeOfAnswers(face) || Faces.Px[face] <= 0 || (set.IsPerson && Faces.Px[face] < LookAlikeMinimumPx))
    {
      return;
    }

    var scores = PersonScores(face, trustedOnly: set.IsPerson);
    var link = set.Link;
    if (Intents.SetAsideCount > 0 && !Intents.AskAgain[face])
    {
      var setAside = TopThreeMean(face, other => Intents.Answer[other] == FaceAnswer.SetAside);
      if (setAside >= link + LookAlikeAboveLink && setAside - scores.BestScore >= LookAlikeMargin)
      {
        LookAlikeScore[face] = setAside;
        return;
      }
    }

    if (!set.IsPerson)
    {
      if (scores.Best >= 0 && scores.BestScore >= set.SuggestFrom)
      {
        SuggestionPerson[face] = scores.Best;
        SuggestionScore[face] = scores.BestScore;
      }

      return;
    }

    var knnMargin = scores.BestScore - Math.Max(scores.SecondScore, Neighbours.Bound(face));
    if (Faces.Px[face] < SuggestionMinimumPx
        || scores.Best < 0
        || scores.BestScore < set.SuggestFrom
        || knnMargin < SuggestionMargin)
    {
      return;
    }

    var person = scores.Best;
    var context = Items[Faces.Item[face]];
    if (!persons[person].CanAppearAt(context.CaptureTime, context.Surface)
        || AutomaticFaceNaming.HasExtremeAgeContradiction(Faces, context, persons[person], face))
    {
      return;
    }

    Span<float> unit = stackalloc float[FaceEmbeddingMatrix.Dimensions];
    Faces.Embeddings.CopyUnit(face, unit);
    var hasAvg = Averages.HasAverage(person);
    var ownAvg = hasAvg ? Averages.Dot(unit, person) : float.NaN;
    var established = hasAvg && Averages.ReferenceCount(person) >= EstablishedReferenceCount;

    // Fast O(1) rejection before touching any competitor averages or neighbour clusters.
    if (established)
    {
      if (scores.BestCount < MinimumTrustedNeighbours)
      {
        return;
      }

      var canPassStandard = ownAvg >= PersonFaceReview.GroupOwnerLikeness;
      var canPassEscapeHatch = scores.BestCount >= EscapeHatchMinimumNeighbours
          && scores.BestScore >= EscapeHatchMinimumKnn
          && knnMargin >= EscapeHatchMinimumMargin
          && ownAvg >= EscapeHatchMinimumAverageLikeness;
      if (!canPassStandard && !canPassEscapeHatch)
      {
        return;
      }
    }
    else
    {
      var smallFloor = Math.Max(Calibration.Link, PersonFaceReview.GroupOwnerLikeness);
      if (scores.BestScore < smallFloor)
      {
        return;
      }
    }

    // Competitor check: O(k) kNN neighbours first for immediate rejection, then early-exit global average scan on
    // surviving candidates so a closer person outside the top-k neighbour row can never be missed.
    var escapeHatchEligible = established
        && scores.BestCount >= EscapeHatchMinimumNeighbours
        && scores.BestScore >= EscapeHatchMinimumKnn
        && knnMargin >= EscapeHatchMinimumMargin
        && ownAvg >= EscapeHatchMinimumAverageLikeness;
    var rejectAbove = established
        ? (escapeHatchEligible ? ownAvg : ownAvg - SuggestionMargin)
        : (hasAvg ? ownAvg : float.MaxValue);
    var bestOtherAvg = hasAvg ? BestOtherAverage(face, person, unit, rejectAbove, scores.Second) : -1f;

    // Do not steal faces from a cohesive unassigned stranger cluster unless the face clearly meets GroupOwners strength.
    var clearlyMatchesPerson = hasAvg
        && ownAvg >= PersonFaceReview.GroupOwnerLikeness
        && (bestOtherAvg < 0f || ownAvg - bestOtherAvg >= PersonFaceReview.GroupOwnerMargin);
    if (!clearlyMatchesPerson && HasCloserUnassignedCluster(face, scores.BestScore))
    {
      return;
    }

    if (established)
    {
      var standardPass = ownAvg >= PersonFaceReview.GroupOwnerLikeness
          && ownAvg >= bestOtherAvg
          && (bestOtherAvg < 0f || ownAvg - bestOtherAvg >= SuggestionMargin);
      var escapeHatchPass = escapeHatchEligible && ownAvg >= bestOtherAvg;
      if (!standardPass && !escapeHatchPass)
      {
        return;
      }
    }
    else if (hasAvg && bestOtherAvg >= 0f && ownAvg < bestOtherAvg)
    {
      return;
    }

    SuggestionPerson[face] = person;
    SuggestionScore[face] = scores.BestScore;
  }

  /// <summary>
  /// Whether an unassigned face belonging to an unknown group owned by <paramref name="person"/> also passes the
  /// lifespan, extreme-age, and uncontested average-face sanity checks before being offered as <paramref name="person"/>.
  /// </summary>
  internal bool PassesGroupSuggestionGate(int face, int person)
  {
    if (person < 0 || person >= persons.Count || !Fits(person, face))
    {
      return false;
    }

    if (!SetOf(face).IsPerson)
    {
      return true;
    }

    var context = Items[Faces.Item[face]];
    if (!persons[person].CanAppearAt(context.CaptureTime, context.Surface)
        || AutomaticFaceNaming.HasExtremeAgeContradiction(Faces, context, persons[person], face))
    {
      return false;
    }

    if (!Averages.HasAverage(person))
    {
      return true;
    }

    Span<float> unit = stackalloc float[FaceEmbeddingMatrix.Dimensions];
    Faces.Embeddings.CopyUnit(face, unit);
    var ownAvg = Averages.Dot(unit, person);
    if (ownAvg < PersonFaceReview.GroupOwnerLikeness)
    {
      return false;
    }

    var bestOtherAvg = BestOtherAverage(face, person, unit, ownAvg - SuggestionMargin);
    return bestOtherAvg < 0f || (ownAvg >= bestOtherAvg && ownAvg - bestOtherAvg >= SuggestionMargin);
  }

  /// <summary>
  /// Highest average-face likeness among competing active persons. Checks the face's kNN neighbourhood first in O(k)
  /// to reject contested faces immediately; only when no neighbour exceeds <paramref name="rejectAbove"/> does it run
  /// an early-exit scan over remaining person averages so a closer person outside the top-k row is never missed.
  /// </summary>
  private float BestOtherAverage(int face, int person, ReadOnlySpan<float> unit, float rejectAbove, int extraCandidate = -1)
  {
    var localBest = BestOtherAverageFromNeighbours(face, person, unit, extraCandidate);
    if (localBest > rejectAbove)
    {
      return localBest;
    }

    var globalBest = Averages.MaxOtherWithEarlyExit(
        unit,
        person,
        rejectAbove,
        candidate => candidate < persons.Count && persons[candidate].Fits(FaceSetKind.Person),
        FaceSetKind.Person);
    return Math.Max(localBest, globalBest);
  }

  /// <summary>
  /// Highest average-face likeness among distinct competing persons present in <paramref name="face"/>'s kNN
  /// neighbourhood (plus optional <paramref name="extraCandidate"/>), bounded to O(k) instead of scanning all persons.
  /// Returns -1 when no competing person with an average face appears in the neighbourhood.
  /// </summary>
  private float BestOtherAverageFromNeighbours(int face, int person, ReadOnlySpan<float> unit, int extraCandidate = -1)
  {
    var ids = Neighbours.Faces(face);
    Span<int> checkedPersons = stackalloc int[ids.Length + 1];
    var checkedCount = 0;
    var best = -1f;

    if (extraCandidate >= 0 && extraCandidate != person && extraCandidate < persons.Count
        && persons[extraCandidate].Fits(FaceSetKind.Person) && Averages.HasAverage(extraCandidate))
    {
      checkedPersons[checkedCount++] = extraCandidate;
      best = Averages.Dot(unit, extraCandidate);
    }

    for (var j = 0; j < ids.Length; j++)
    {
      var candidate = Owner[ids[j]];
      if (candidate < 0 || candidate == person || candidate >= persons.Count
          || !persons[candidate].Fits(FaceSetKind.Person) || !Averages.HasAverage(candidate)
          || checkedPersons[..checkedCount].IndexOf(candidate) >= 0)
      {
        continue;
      }

      checkedPersons[checkedCount++] = candidate;
      var dot = Averages.Dot(unit, candidate);
      if (dot > best)
      {
        best = dot;
      }
    }

    return best;
  }

  /// <summary>
  /// Combined confidence of an unassigned face offered as <paramref name="person"/>, used to sort suggested tiles
  /// strongest first consistently across the Faces tab, Review faces modal, and person previews.
  /// </summary>
  internal float SuggestionConfidence(int face, int person, Span<float> unit)
  {
    var knn = SuggestionPerson[face] == person ? SuggestionScore[face] : -1f;
    if (!SetOf(face).IsPerson || !Averages.HasAverage(person))
    {
      return knn >= 0f ? knn : 0f;
    }

    Faces.Embeddings.CopyUnit(face, unit);
    var avg = Averages.Dot(unit, person);
    return knn >= 0f ? (avg * 0.6f) + (knn * 0.4f) : avg;
  }

  /// <summary>Whether <paramref name="face"/> is trusted as a neighbour when suggesting other faces (computed lazily).</summary>
  internal bool IsTrustedNeighbour(int face)
  {
    if (face < 0 || face >= trustedOwnerFace.Length)
    {
      return false;
    }

    var state = Volatile.Read(ref trustedOwnerFace[face]);
    if (state != TrustedUnknown)
    {
      return state == TrustedYes;
    }

    Span<float> unit = stackalloc float[FaceEmbeddingMatrix.Dimensions];
    Span<float> scratch = stackalloc float[FaceEmbeddingMatrix.Dimensions];
    var trusted = ComputeTrustedOwnerFace(face, unit, scratch);
    Volatile.Write(ref trustedOwnerFace[face], trusted ? TrustedYes : TrustedNo);
    return trusted;
  }

  private bool HasCloserUnassignedCluster(int face, float bestScore)
  {
    var ids = Neighbours.Faces(face);
    var sims = Neighbours.Similarities(face);
    var item = Faces.Item[face];
    var closer = 0;
    for (var j = 0; j < ids.Length; j++)
    {
      if (sims[j] <= bestScore)
      {
        break;
      }

      var other = ids[j];
      if (Owner[other] < 0 && Faces.Item[other] != item)
      {
        closer++;
        if (closer >= StrangerClusterGuardCount)
        {
          return true;
        }
      }
    }

    return false;
  }

  private void RefreshTrustedOwnerFaces(HashSet<int> resolved, HashSet<int> changedPersons, HashSet<int> affected)
  {
    foreach (var face in resolved)
    {
      Volatile.Write(ref trustedOwnerFace[face], TrustedUnknown);
    }

    if (changedPersons.Count == 0)
    {
      return;
    }

    Span<float> unit = stackalloc float[FaceEmbeddingMatrix.Dimensions];
    Span<float> scratch = stackalloc float[FaceEmbeddingMatrix.Dimensions];
    foreach (var changedPerson in changedPersons)
    {
      if (changedPerson < 0 || changedPerson >= ownedFaces.Count)
      {
        continue;
      }

      foreach (var face in ownedFaces[changedPerson])
      {
        var previous = Volatile.Read(ref trustedOwnerFace[face]);
        if (previous == TrustedUnknown)
        {
          continue;
        }

        var next = ComputeTrustedOwnerFace(face, unit, scratch) ? TrustedYes : TrustedNo;
        if (next != previous)
        {
          Volatile.Write(ref trustedOwnerFace[face], next);
          foreach (var holder in reverse.HoldersOf(face))
          {
            affected.Add(holder);
          }
        }
      }
    }
  }

  private bool ComputeTrustedOwnerFace(int face, Span<float> unit, Span<float> scratch)
  {
    var person = Owner[face];
    if (person < 0 || person >= persons.Count || !SetOf(face).IsPerson)
    {
      return false;
    }

    if (!Averages.HasAverage(person))
    {
      return true;
    }

    var refs = Averages.ReferenceCount(person);
    var isUser = OwnerSource[face] == FaceOwnerSource.User;
    if (refs < EstablishedReferenceCount && isUser)
    {
      return true;
    }

    var own = Averages.LeaveOneOutLikeness(face, person, IsReference(face), unit, scratch);
    if (own < PersonFaceReview.LookAgainBelow)
    {
      return false;
    }

    if (own < PersonFaceReview.SureLikeness)
    {
      var bestOther = BestOtherAverageFromNeighbours(face, person, unit);
      if (bestOther > own)
      {
        return false;
      }
    }

    return true;
  }

  /// <summary>
  /// Per named person, the mean of their three most alike faces among this face's nearest faces (fewer when they
  /// have fewer there), leaving out faces in the same minnex item, persons already in that minnex item (both kept in a
  /// collage) and persons the user said the face is not. With <paramref name="trustedOnly"/>, weak-fit and Look again
  /// neighbours are excluded so outliers cannot generate new suggestions. Returns the best and the second-best person
  /// (scores −1 when absent).
  /// </summary>
  /// <remarks>With <paramref name="leaveOut"/>, that person is left out too, as when they were not in the library (how the
  /// thresholds of an animal set are measured for animals whose pet is a stranger).</remarks>
  internal PersonScoreRanking PersonScores(int face, int leaveOut = -1, bool trustedOnly = false)
  {
    var ids = Neighbours.Faces(face);
    var sims = Neighbours.Similarities(face);
    var item = Faces.Item[face];
    // In a collage one person can be on many faces, also the faces next to this one.
    var collage = Items[item].Surface == CaptureSurface.Collage;
    Span<int> who = stackalloc int[ids.Length];
    Span<float> top = stackalloc float[ids.Length * 3];
    Span<int> taken = stackalloc int[ids.Length];
    var count = 0;
    for (var j = 0; j < ids.Length; j++)
    {
      var other = ids[j];
      var person = Owner[other];
      if (person < 0 || person == leaveOut || (trustedOnly && !IsTrustedNeighbour(other)) || !Fits(person, face) || (!collage && (Faces.Item[other] == item || IsPresent(item, person))) || Intents.IsRejected(face, person))
      {
        continue;
      }

      var slot = who[..count].IndexOf(person);
      if (slot < 0)
      {
        slot = count++;
        who[slot] = person;
        taken[slot] = 0;
      }

      // Lists are nearest first, so the first three of a person are their three most alike.
      if (taken[slot] < 3)
      {
        top[(slot * 3) + taken[slot]++] = sims[j];
      }
    }

    var ranking = new PersonScoreRanking(-1, -1f, -1, -1f, 0);
    for (var slot = 0; slot < count; slot++)
    {
      var sum = 0f;
      for (var t = 0; t < taken[slot]; t++)
      {
        sum += top[(slot * 3) + t];
      }

      var mean = sum / taken[slot];
      if (mean > ranking.BestScore)
      {
        ranking = new PersonScoreRanking(who[slot], mean, ranking.Best, ranking.BestScore, taken[slot]);
      }
      else if (mean > ranking.SecondScore)
      {
        ranking = ranking with { Second = who[slot], SecondScore = mean };
      }
    }

    return ranking;
  }

  /// <summary>The mean of the three most alike faces among this face's nearest faces that meet a test, in other minnex items; −1 without any.</summary>
  internal float TopThreeMean(int face, Func<int, bool> test)
  {
    var ids = Neighbours.Faces(face);
    var sims = Neighbours.Similarities(face);
    var item = Faces.Item[face];
    var sum = 0f;
    var taken = 0;
    for (var j = 0; j < ids.Length && taken < 3; j++)
    {
      if (Faces.Item[ids[j]] != item && test(ids[j]))
      {
        sum += sims[j];
        taken++;
      }
    }

    return taken == 0 ? -1f : sum / taken;
  }

  private static T[] Filled<T>(int length, T value)
  {
    var array = new T[length];
    Array.Fill(array, value);
    return array;
  }
}

/// <summary>The best and second-best person for a face by its nearest named faces; −1 when absent.</summary>
public readonly record struct PersonScoreRanking(int Best, float BestScore, int Second, float SecondScore, int BestCount = 0);

/// <summary>The automatic names a check forgot before naming again, the persons checked, and the relearning of their faces.</summary>
public sealed record ForgottenNames(IReadOnlyList<int> Persons, IReadOnlyDictionary<int, AutomaticFaceName> Names, RelearnResult? Relearned);

/// <summary>How many faces an answer touched, and the persons whose average face changed.</summary>
public sealed record RelearnResult(int AffectedFaces, IReadOnlyList<int> ChangedPersons)
{
  /// <summary>The faces touched: their owners, suggestions, look-alike set-asides and groups may have changed.</summary>
  public IReadOnlyList<int> Faces { get; init; } = [];
}

public static class FaceQuality
{
  public const int GoodMinimumPx = 48;
  public const float GoodMinimumScore = 0.85f;
  public const float GoodMaximumYaw = 0.35f;

  /// <summary>
  /// The 25th percentile of sharpness over the detected faces of people there are (the element at a quarter of the
  /// sorted list): the rows of faces that went hold no face (no pixels, no sharpness), and a change that takes many
  /// faces away (copies of one photo folded) must not lower the floor to nothing. Animal faces have no sharpness.
  /// </summary>
  public static float SharpnessFloor(FaceLearningFaces faces)
  {
    var present = new List<float>(faces.Count);
    for (var face = 0; face < faces.Count; face++)
    {
      if (faces.Px[face] > 0 && faces.SetOf(face) == FaceSetKind.Person)
      {
        present.Add(faces.Sharpness[face]);
      }
    }

    return SharpnessFloor(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(present));
  }

  public static float SharpnessFloor(ReadOnlySpan<float> sharpness)
  {
    if (sharpness.IsEmpty)
    {
      return 0;
    }

    var sorted = sharpness.ToArray();
    Array.Sort(sorted);
    return sorted[(int)Math.Floor(sorted.Length * 0.25)];
  }

  /// <summary>
  /// A good face may start an unknown group: a face of people large, sure, frontal and sharp enough; any animal face
  /// there is (an animal set has no size or quality floors, as the pets on main had none).
  /// </summary>
  public static bool IsGood(FaceLearningFaces faces, int face, float sharpnessFloor) =>
          faces.SetOf(face) != FaceSetKind.Person ? faces.Px[face] > 0 :
          faces.Px[face] >= GoodMinimumPx
          && faces.Score[face] >= GoodMinimumScore
          && faces.Yaw[face] <= GoodMaximumYaw
          && faces.Sharpness[face] >= sharpnessFloor;
}
