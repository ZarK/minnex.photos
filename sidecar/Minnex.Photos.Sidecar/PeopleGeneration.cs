using Minnex.Photos.Sidecar.People;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Dense numbers for ids that stay the same for the life of the people service, so derived values
/// of one learning state compare with those of the next. Numbers are appended, never reused.
/// </summary>
internal sealed class OrdinalTable
{
  private readonly Dictionary<string, int> ordinals = new(StringComparer.Ordinal);
  private readonly List<string> ids = new();

  public int Count
  {
    get
    {
      lock (ordinals)
      {
        return ids.Count;
      }
    }
  }

  public int OrdinalOf(string id)
  {
    lock (ordinals)
    {
      if (!ordinals.TryGetValue(id, out var ordinal))
      {
        ordinal = ids.Count;
        ordinals[id] = ordinal;
        ids.Add(id);
      }

      return ordinal;
    }
  }

  public bool TryGet(string id, out int ordinal)
  {
    lock (ordinals)
    {
      return ordinals.TryGetValue(id, out ordinal);
    }
  }

  public string IdOf(int ordinal)
  {
    lock (ordinals)
    {
      return ids[ordinal];
    }
  }
}

/// <summary>A fit of a face to its owner, as it was stored.</summary>
internal readonly record struct StoredFit(float Likeness, int OtherPerson, float OtherLikeness, FaceFitBand Band);

/// <summary>
/// One state of face learning over the whole library: a <see cref="FaceLearningSession"/> over the
/// faces of the <see cref="FaceLibrary"/>, with the maps from its dense numbers to face, minnex item
/// and person ids, the names of each minnex item, the twin sets and the fits of owned faces. Face
/// numbers are library rows; minnex item number 0 holds the rows of faces that went. The session
/// learns every learning set of the library (people, cats, dogs) by the same code, each with its
/// own thresholds; the sets share the one list of minnex items.
/// </summary>
internal sealed class PeopleGeneration
{
  /// <summary>How many changes <see cref="ChangedSince"/> can look back over.</summary>
  private const int MaximumKeptChanges = 64;

  // The faces each change touched, by the version it made; null for a change of any face.
  private readonly List<(long Version, HashSet<int>? Faces)> changes = new();

  private PeopleGeneration(
      string[] faceIds,
      long[] faceOrdinals,
      OrdinalTable items,
      OrdinalTable persons,
      Dictionary<string, PersonRecord> personRecords,
      FaceItemNames[] names,
      Dictionary<int, List<DrawnFaceRow>> drawnFaces,
      Dictionary<int, FaceItemNames> embeddedNames,
      Dictionary<string, int> rowOfFace,
      string embeddingModel,
      long intentCursor)
  {
    FaceIds = faceIds;
    FaceOrdinals = faceOrdinals;
    Items = items;
    Persons = persons;
    PersonRecords = personRecords;
    Names = names;
    DrawnFaces = drawnFaces;
    EmbeddedNames = embeddedNames;
    RowOfFace = rowOfFace;
    EmbeddingModel = embeddingModel;
    IntentCursor = intentCursor;
    Fits = new StoredFit?[faceIds.Length];
    FitOwner = new int[faceIds.Length];
    Array.Fill(FitOwner, -1);
  }

  public FaceLearningSession Session { get; private set; } = null!;

  /// <summary>The learning set of a face row.</summary>
  public FaceSetKind SetOfFace(int row) => Session.Faces.SetOf(row);

  /// <summary>The photos the user put with each pet, by minnex item number: each pet with the animal set of its species, or null.</summary>
  public Dictionary<int, List<(int Pet, FaceSetKind? Species)>> PetPhotos { get; } = new();

  /// <summary>By face row; empty for the rows of faces that went.</summary>
  public string[] FaceIds { get; }

  public long[] FaceOrdinals { get; }

  public OrdinalTable Items { get; }

  public OrdinalTable Persons { get; }

  public Dictionary<string, PersonRecord> PersonRecords { get; }

  /// <summary>By minnex item number; the session reads this array.</summary>
  public FaceItemNames[] Names { get; }

  /// <summary>The faces the user drew, by minnex item number.</summary>
  public Dictionary<int, List<DrawnFaceRow>> DrawnFaces { get; }

  /// <summary>The face regions and tagged persons the files of a minnex item name, by minnex item number.</summary>
  public Dictionary<int, FaceItemNames> EmbeddedNames { get; }

  /// <summary>The minnex items whose face regions are the ones Apple Photos gave (an osxphotos record), by minnex item number.</summary>
  public HashSet<int> AppleNamedItems { get; } = new();

  public Dictionary<string, int> RowOfFace { get; }

  public string EmbeddingModel { get; }

  /// <summary>The intent change set the generation's intent was read at; later ones are applied to it.</summary>
  public long IntentCursor { get; set; }

  /// <summary>By minnex item number: the aspect ratio of the picture it shows, or 0 when unknown.</summary>
  public float[] AspectRatios { get; private set; } = Array.Empty<float>();

  /// <summary>By minnex item number: whether the item's shown revision had a stored thumbnail when the state was built.</summary>
  public bool[] HasThumbnail { get; private set; } = Array.Empty<bool>();

  /// <summary>The <c>thumbnail_artifacts</c> stamp read before <see cref="HasThumbnail"/> was built.</summary>
  public long ThumbnailStamp { get; private set; }

  /// <summary>Per face row, the lowest face row of its twin set.</summary>
  public int[] TwinSet { get; private set; } = Array.Empty<int>();

  /// <summary>Per face row, the size of its twin set.</summary>
  public int[] TwinSize { get; private set; } = Array.Empty<int>();

  // The face rows of each twin set, ascending, as offsets by set into one list.
  private int[] twinOffsets = [0];
  private int[] twinMembers = [];

  /// <summary>Per face row, how well it fits its owner, when it had one at the last fit.</summary>
  public StoredFit?[] Fits { get; }

  /// <summary>Per face row, the owner its fit was computed for (−1 for none).</summary>
  public int[] FitOwner { get; }

  /// <summary>Raised on every change of the learning state; queries cache by it.</summary>
  public long Version { get; private set; }

  public int ItemCount => Session.Items.Count;

  /// <summary>
  /// Marks a change of the learning state: the faces whose learned values may have changed, or
  /// null when any may have. Call it under the state's write lock.
  /// </summary>
  public void Touch(IEnumerable<int>? faces)
  {
    Version++;
    changes.Add((Version, faces is null ? null : new HashSet<int>(faces)));
    if (changes.Count > MaximumKeptChanges)
    {
      changes.RemoveRange(0, changes.Count - MaximumKeptChanges);
    }
  }

  /// <summary>
  /// The faces changed after <paramref name="version"/> up to now, or null when any face may have
  /// changed or the changes since are no longer known.
  /// </summary>
  public HashSet<int>? ChangedSince(long version)
  {
    if (version == Version)
    {
      return new HashSet<int>();
    }

    var first = changes.FindIndex(change => change.Version == version + 1);
    if (first < 0 || changes[^1].Version != Version)
    {
      return null;
    }

    var faces = new HashSet<int>();
    for (var index = first; index < changes.Count; index++)
    {
      if (changes[index].Faces is not { } changed)
      {
        return null;
      }

      faces.UnionWith(changed);
    }

    return faces;
  }

  public string? PersonId(int ordinal) => ordinal >= 0 && ordinal < Persons.Count ? Persons.IdOf(ordinal) : null;

  public PersonRecord? Person(int ordinal) =>
      PersonId(ordinal) is { } id && PersonRecords.TryGetValue(id, out var record) ? record : null;

  /// <summary>The person number an id stands for now, through merges; −1 when unknown.</summary>
  public int PersonOrdinal(string? personId) =>
      PeopleInputs.Resolve(PersonRecords, personId) is { } resolved && Persons.TryGet(resolved, out var ordinal) ? ordinal : -1;

  public int ItemOrdinal(string minnexItemId) => Items.TryGet(minnexItemId, out var ordinal) ? ordinal : -1;

  public string ItemId(int item) => Items.IdOf(item);

  /// <summary>
  /// Builds a learning state from the library and the database: persons, face intent, drawn faces,
  /// the names in the files of minnex items (<paramref name="embedded"/>, by minnex item id), minnex
  /// item facts, the calibration of the embedding model and the stored automatic names. The library
  /// is read under <paramref name="libraryGate"/>; everything after runs without it.
  /// </summary>
  public static PeopleGeneration Build(
      SqliteConnection connection,
      FaceLibrary library,
      object libraryGate,
      OrdinalTable items,
      OrdinalTable persons,
      FaceCalibrationResult calibration,
      IReadOnlyDictionary<string, EmbeddedItemNames> embedded)
  {
    var intentCursor = PeopleInputs.ReadIntentCursor(connection);
    var personRecords = PeopleInputs.ReadPersons(connection);
    foreach (var id in personRecords.Keys)
    {
      persons.OrdinalOf(id);
    }

    var answers = PeopleInputs.ReadAnswers(connection);
    var rejections = PeopleInputs.ReadRejections(connection);
    var apart = PeopleInputs.ReadPairsApart(connection);
    var drawn = PeopleInputs.ReadDrawnFaces(connection);
    var automaticNames = PeopleInputs.ReadAutomaticNames(connection);
    var automaticNaming = PeopleInputs.ReadAutomaticNaming(connection);
    var petPhotos = PeopleInputs.ReadPetPhotos(connection);

    int count;
    string[] faceIds;
    long[] faceOrdinals;
    int[] faceItem;
    int[] px;
    float[] score;
    float[] sharpness;
    float[] yaw;
    float[] boxes;
    byte[] faceSet;
    int[] setRow;
    Int8EmbeddingSet[] sets;
    int[] neighbourFaces;
    float[] neighbourSims;
    if (items.Count == 0)
    {
      // Number 0 holds the rows of faces that went.
      items.OrdinalOf(string.Empty);
    }

    lock (libraryGate)
    {
      count = library.Rows.Count;
      sets = library.Sets.Select(set => set.Embeddings).ToArray();
      faceIds = new string[count];
      faceOrdinals = new long[count];
      faceItem = new int[count];
      px = new int[count];
      score = new float[count];
      sharpness = new float[count];
      yaw = new float[count];
      boxes = new float[count * 4];
      faceSet = new byte[count];
      setRow = new int[count];
      neighbourFaces = new int[count * FaceLibrary.K];
      neighbourSims = new float[count * FaceLibrary.K];
      Array.Fill(neighbourFaces, -1);
      for (var row = 0; row < count; row++)
      {
        var entry = library.Rows[row];
        faceOrdinals[row] = entry.Ordinal;
        faceSet[row] = (byte)entry.Set;
        setRow[row] = entry.SetRow;
        if (entry.Removed)
        {
          faceIds[row] = string.Empty;
          continue;
        }

        faceIds[row] = entry.Id;
        faceItem[row] = items.OrdinalOf(entry.MinnexItemId);
        px[row] = entry.Px;
        score[row] = entry.Score;
        sharpness[row] = entry.Sharpness;
        yaw[row] = entry.Yaw;
        entry.Box.CopyTo(boxes, row * 4);
        var j = 0;
        foreach (var (neighbour, cosine) in library.NeighborsOf(row))
        {
          if (neighbour >= count || j >= FaceLibrary.K)
          {
            continue;
          }

          neighbourFaces[(row * FaceLibrary.K) + j] = neighbour;
          neighbourSims[(row * FaceLibrary.K) + j] = FaceLibrary.Quantize(cosine) / 127f;
          j++;
        }
      }
    }

    var drawnFaces = new Dictionary<int, List<DrawnFaceRow>>();
    foreach (var face in drawn)
    {
      var item = items.OrdinalOf(face.MinnexItemId);
      if (!drawnFaces.TryGetValue(item, out var list))
      {
        list = new List<DrawnFaceRow>();
        drawnFaces[item] = list;
      }

      list.Add(face);
    }

    // A minnex item whose files name someone has people even without a detected face, as has a photo put with a pet.
    foreach (var itemId in embedded.Keys.Concat(petPhotos.Select(photo => photo.MinnexItemId)))
    {
      items.OrdinalOf(itemId);
    }

    // Minnex items numbered later (by answers that arrive while this state is built) wait for the next state.
    var initialItemCount = items.Count;
    var itemIds = Enumerable.Range(1, initialItemCount - 1).Select(items.IdOf).ToArray();
    var thumbnailStamp = PeopleInputs.ReadThumbnailStamp(connection);
    var facts = PeopleInputs.ReadItemFacts(connection, itemIds);

    // Leave out any row whose minnex item resolves to no active minnex item; a row under a retired alias of a merge stays
    // and resolves to its active survivor.
    var droppedAny = false;
    for (var row = 0; row < count; row++)
    {
      if (faceIds[row].Length == 0)
      {
        continue;
      }

      var rawItemId = items.IdOf(faceItem[row]);
      if (!facts.TryGetValue(rawItemId, out var fact) || !fact.Active)
      {
        faceIds[row] = string.Empty;
        faceItem[row] = 0;
        px[row] = 0;
        score[row] = 0;
        sharpness[row] = 0;
        yaw[row] = 0;
        Array.Clear(boxes, row * 4, 4);
        Array.Fill(neighbourFaces, -1, row * FaceLibrary.K, FaceLibrary.K);
        Array.Clear(neighbourSims, row * FaceLibrary.K, FaceLibrary.K);
        droppedAny = true;
        continue;
      }

      if (fact.ResolvedId is { } resolvedId && resolvedId != rawItemId)
      {
        faceItem[row] = items.OrdinalOf(resolvedId);
        if (facts.TryGetValue(resolvedId, out var existing))
        {
          if (fact.HasThumbnail && !existing.HasThumbnail)
          {
            facts[resolvedId] = existing with { HasThumbnail = true };
          }
        }
        else
        {
          facts[resolvedId] = fact;
        }
      }
    }

    if (droppedAny)
    {
      for (var row = 0; row < count; row++)
      {
        if (faceIds[row].Length == 0)
        {
          continue;
        }

        var baseOffset = row * FaceLibrary.K;
        var write = 0;
        for (var j = 0; j < FaceLibrary.K; j++)
        {
          var neighbour = neighbourFaces[baseOffset + j];
          if (neighbour < 0)
          {
            break;
          }

          if (faceIds[neighbour].Length == 0)
          {
            continue;
          }

          neighbourFaces[baseOffset + write] = neighbour;
          neighbourSims[baseOffset + write] = neighbourSims[baseOffset + j];
          write++;
        }

        for (var j = write; j < FaceLibrary.K; j++)
        {
          neighbourFaces[baseOffset + j] = -1;
          neighbourSims[baseOffset + j] = 0;
        }
      }
    }

    var rowOfFace = new Dictionary<string, int>(count, StringComparer.Ordinal);
    for (var row = 0; row < count; row++)
    {
      if (faceIds[row].Length > 0)
      {
        rowOfFace[faceIds[row]] = row;
      }
    }

    var itemCount = items.Count;
    var learningItems = new FaceLearningItem[itemCount];
    var aspectRatios = new float[itemCount];
    var hasThumbnail = new bool[itemCount];
    for (var item = 1; item < itemCount; item++)
    {
      if (facts.TryGetValue(items.IdOf(item), out var fact) && fact.Active)
      {
        learningItems[item] = new FaceLearningItem(fact.CaptureTime, fact.CaptureSecond, Surface: fact.Surface, ReliableCaptureTime: fact.ReliableCaptureTime, Lightness: fact.Lightness, PickScore: fact.PickScore);
        aspectRatios[item] = (float)(fact.AspectRatio ?? 0);
        hasThumbnail[item] = fact.HasThumbnail;
      }
    }

    var ageEst = new float[count];
    var ageSd = new float[count];
    var isTier2Age = new bool[count];
    var visualQuality = new FaceVisualQuality[count];
    Array.Fill(ageEst, float.NaN);
    Array.Fill(ageSd, float.NaN);
    var activeFaceIds = rowOfFace.Keys.ToArray();
    if (activeFaceIds.Length > 0)
    {
      var storedAges = PeopleInputs.ReadFaceAges(connection, activeFaceIds);
      foreach (var (faceId, age) in storedAges)
      {
        if (rowOfFace.TryGetValue(faceId, out var row))
        {
          ageEst[row] = age.AgeEst;
          ageSd[row] = age.AgeSd;
          isTier2Age[row] = age.IsTier2;
        }
      }

      var storedQuality = PeopleInputs.ReadFaceVisualQuality(connection, activeFaceIds);
      foreach (var (faceId, quality) in storedQuality)
      {
        if (rowOfFace.TryGetValue(faceId, out var row))
        {
          visualQuality[row] = quality;
        }
      }
    }

    var faces = new FaceLearningFaces(new FaceEmbeddingMatrix(sets, faceSet, setRow), faceItem, px, score, sharpness, yaw, boxes, faceSet, ageEst, ageSd, isTier2Age, visualQuality);
    var neighbours = new FaceNeighbourTable(count, FaceLibrary.K, neighbourFaces, neighbourSims);
    var generation = new PeopleGeneration(
        faceIds,
        faceOrdinals,
        items,
        persons,
        personRecords,
        new FaceItemNames[itemCount],
        drawnFaces,
        new Dictionary<int, FaceItemNames>(),
        rowOfFace,
        library.EmbeddingModel,
        intentCursor);

    var intents = new FaceIntentState(count) { AutomaticNaming = automaticNaming };
    foreach (var (faceId, answer) in answers)
    {
      if (rowOfFace.TryGetValue(faceId, out var row))
      {
        generation.ApplyAnswer(intents, row, answer);
      }
    }

    foreach (var (faceId, personId) in rejections)
    {
      if (rowOfFace.TryGetValue(faceId, out var row) && generation.PersonOrdinal(personId) is var person and >= 0)
      {
        intents.Reject(row, person);
      }
    }

    foreach (var (a, b) in apart)
    {
      if (rowOfFace.TryGetValue(a, out var rowA) && rowOfFace.TryGetValue(b, out var rowB))
      {
        intents.KeepApart(rowA, rowB);
      }
    }

    generation.ResolveEmbeddedNames(embedded, EmbeddedPersonNames.PersonsByName(connection, personRecords));
    foreach (var photos in PeopleInputs.ReadPhotosTakenOutOfPets(connection).GroupBy(photo => photo.MinnexItemId))
    {
      if (items.TryGet(photos.Key, out var item) && generation.EmbeddedNames.TryGetValue(item, out var files))
      {
        generation.FileNames[item] = files;
        generation.SetEmbeddedNames(item, generation.WithoutPets(files, photos.Select(photo => photo.PetId)));
      }
    }

    foreach (var photo in petPhotos)
    {
      if (items.TryGet(photo.MinnexItemId, out var item) && item < itemCount && generation.PersonOrdinal(photo.PetId) is var pet and >= 0
          && generation.Person(pet)?.Learning is { Active: true } learning)
      {
        generation.AddPetPhoto(item, pet, learning.Species);
      }
    }

    var rowsOfItem = new Dictionary<int, List<int>>();
    for (var row = 0; row < count; row++)
    {
      if (faceIds[row].Length > 0 && faceSet[row] != (byte)FaceSetKind.Person && generation.PetPhotos.ContainsKey(faceItem[row]))
      {
        if (!rowsOfItem.TryGetValue(faceItem[row], out var rows))
        {
          rows = new List<int>();
          rowsOfItem[faceItem[row]] = rows;
        }

        rows.Add(row);
      }
    }

    foreach (var item in generation.PetPhotos.Keys)
    {
      generation.FileNames.TryAdd(item, generation.EmbeddedNames.GetValueOrDefault(item));
      generation.EmbeddedNames[item] = generation.WithPetPhotos(item, generation.EmbeddedNames.GetValueOrDefault(item), rowsOfItem.GetValueOrDefault(item), faceSet, boxes);
    }
    for (var item = 0; item < itemCount; item++)
    {
      generation.Names[item] = generation.NamesOf(item, answers);
    }

    var named = new Dictionary<int, AutomaticFaceName>();
    foreach (var name in automaticNames)
    {
      if (rowOfFace.TryGetValue(name.FaceId, out var row) && generation.PersonOrdinal(name.PersonId) is var person and >= 0)
      {
        named[row] = new AutomaticFaceName(person, name.Rule == "a" ? AutomaticNamingRule.ByNeighbours : AutomaticNamingRule.Direct, name.Likeness, name.Margin, name.Pass);
      }
    }

    var personCount = persons.Count;
    var learningPersons = Enumerable.Range(0, personCount)
        .Select(ordinal => personRecords.TryGetValue(persons.IdOf(ordinal), out var record) ? record.Learning : new LearningPerson(false))
        .ToArray();
    generation.AspectRatios = aspectRatios;
    generation.HasThumbnail = hasThumbnail;
    generation.ThumbnailStamp = thumbnailStamp;
    generation.Session = new FaceLearningSession(faces, neighbours, learningItems, learningPersons, generation.Names, intents, calibration, named, FaceLearningSets.All(calibration));
    return generation;
  }

  /// <summary>
  /// The names the files of a minnex item hold, before the pets the user put it with or took it out of, by minnex item
  /// number.
  /// </summary>
  private Dictionary<int, FaceItemNames> FileNames { get; } = new();

  /// <summary>
  /// Reads again which pets the user put a minnex item with, after a photo was put with a pet or taken out, and makes
  /// the item's names again from them: a pet the user took the photo out of is not named in it by its files either.
  /// The item's names list entry is made by the caller, as for drawn faces.
  /// </summary>
  public void ReadPetPhotosOf(SqliteConnection connection, int item)
  {
    var raw = FileNames.TryGetValue(item, out var kept) ? kept : EmbeddedNames.GetValueOrDefault(item);
    FileNames[item] = raw;
    var files = WithoutPets(raw, PeopleInputs.ReadPhotosTakenOutOfPets(connection, ItemId(item)).Select(photo => photo.PetId));
    PetPhotos.Remove(item);
    foreach (var (petId, _) in PeopleInputs.ReadPetPhotos(connection, ItemId(item)))
    {
      if (PersonOrdinal(petId) is var pet and >= 0 && Person(pet)?.Learning is { Active: true } learning)
      {
        AddPetPhoto(item, pet, learning.Species);
      }
    }

    var faces = Session.Faces;
    var animalFaces = new List<int>();
    foreach (var row in Session.ItemFaces.FacesOf(item))
    {
      if (faces.SetOf(row) != FaceSetKind.Person && FaceIds[row].Length > 0)
      {
        animalFaces.Add(row);
      }
    }

    SetEmbeddedNames(item, WithPetPhotos(item, files, animalFaces, faces.Set ?? new byte[faces.Count], faces.Boxes ?? new float[faces.Count * 4]));
  }

  /// <summary>The names of a minnex item without the regions and tags of these pets.</summary>
  private FaceItemNames WithoutPets(FaceItemNames names, IEnumerable<string> petIds)
  {
    var pets = petIds.Select(PersonOrdinal).Where(pet => pet >= 0).ToHashSet();
    if (pets.Count == 0)
    {
      return names;
    }

    var regions = names.Regions?.Where(region => !pets.Contains(region.Person)).ToArray();
    var tagged = names.Tagged?.Where(person => !pets.Contains(person)).ToArray();
    return names with { Regions = regions is { Length: > 0 } ? regions : null, Tagged = tagged is { Length: > 0 } ? tagged : null };
  }

  private void SetEmbeddedNames(int item, FaceItemNames names)
  {
    if (names == default)
    {
      EmbeddedNames.Remove(item);
    }
    else
    {
      EmbeddedNames[item] = names;
    }
  }

  /// <summary>Records that the user put a photo with a pet, with the animal set of its species (null without one).</summary>
  public void AddPetPhoto(int item, int pet, FaceSetKind? species)
  {
    if (!PetPhotos.TryGetValue(item, out var pets))
    {
      pets = new List<(int, FaceSetKind?)>();
      PetPhotos[item] = pets;
    }

    if (!pets.Contains((pet, species)))
    {
      pets.Add((pet, species));
    }
  }

  /// <summary>
  /// The names of a minnex item with the pets the user put it with: each pet is in the photo, as a person tagged in a
  /// file is; and when exactly one pet of a species is put with the photo and the photo has exactly one animal face of
  /// that species, that face is the pet's, as a face region of a file names a face (a reference face of the pet). A pet
  /// with no species pairs with no face and stays tagged. An answer on the face wins over it, as over a name in a file.
  /// </summary>
  public FaceItemNames WithPetPhotos(int item, FaceItemNames names, IReadOnlyList<int>? animalFaces, byte[] faceSets, float[] boxes)
  {
    if (!PetPhotos.TryGetValue(item, out var pets) || pets.Count == 0)
    {
      return names;
    }

    var tagged = new List<int>(names.Tagged ?? []);
    var regions = new List<MetadataFaceRegion>(names.Regions ?? []);
    foreach (var group in pets.GroupBy(pet => pet.Species))
    {
      foreach (var (pet, _) in group)
      {
        if (!tagged.Contains(pet))
        {
          tagged.Add(pet);
        }
      }

      if (group.Key is null)
      {
        continue;
      }

      var ofSpecies = animalFaces?.Where(row => faceSets[row] == (byte)group.Key).ToList() ?? [];
      if (group.Count() == 1 && ofSpecies.Count == 1)
      {
        var pet = group.First().Pet;
        var o = ofSpecies[0] * 4;
        var alreadyCovered = regions.Exists(region =>
            region.Person == pet
            && FaceOwnership.IntersectionOverUnion(boxes[o], boxes[o + 1], boxes[o + 2], boxes[o + 3], region.CentreX, region.CentreY, region.Width, region.Height) > FaceOwnership.RegionMatchOverlap);
        if (!alreadyCovered)
        {
          regions.Add(new MetadataFaceRegion(pet, boxes[o], boxes[o + 1], boxes[o + 2], boxes[o + 3]));
        }
      }
    }

    return names with { Tagged = tagged.Count > 0 ? [.. tagged] : null, Regions = regions.Count > 0 ? [.. regions] : null };
  }

  /// <summary>Forms the twin sets from the nearest faces and the moments of the minnex items.</summary>
  public void FindTwins()
  {
    TwinSet = FaceTwins.Find(Session.Faces, Session.Neighbours, Session.Items, Session.Sets);
    TwinSize = new int[TwinSet.Length];
    foreach (var set in TwinSet)
    {
      TwinSize[set]++;
    }

    var offsets = new int[TwinSet.Length + 1];
    for (var set = 0; set < TwinSet.Length; set++)
    {
      offsets[set + 1] = offsets[set] + TwinSize[set];
    }

    var members = new int[TwinSet.Length];
    var next = offsets[..^1];
    for (var row = 0; row < TwinSet.Length; row++)
    {
      members[next[TwinSet[row]]++] = row;
    }

    twinOffsets = offsets;
    twinMembers = members;
  }

  /// <summary>The face rows of the twin set a face is in, ascending, the face itself among them.</summary>
  public ReadOnlySpan<int> TwinsOf(int row) =>
      row < TwinSet.Length ? twinMembers.AsSpan(twinOffsets[TwinSet[row]], TwinSize[TwinSet[row]]) : ReadOnlySpan<int>.Empty;

  /// <summary>Sets the answer and "ask again" of one face in the intent state learning reads.</summary>
  public void ApplyAnswer(FaceIntentState intents, int row, FaceAnswerRow? answer)
  {
    var kind = answer?.Answer switch
    {
      "person" => FaceAnswer.Person,
      "none" => FaceAnswer.Nobody,
      "not_a_face" => FaceAnswer.NotAFace,
      "set_aside" => FaceAnswer.SetAside,
      _ => FaceAnswer.NoAnswer,
    };
    var person = kind == FaceAnswer.Person ? PersonOrdinal(answer!.PersonId) : -1;
    if (kind == FaceAnswer.Person && person < 0)
    {
      // An answer naming a person the registry does not know has no effect.
      kind = FaceAnswer.NoAnswer;
    }

    intents.SetAnswer(row, kind, person);
    intents.AskAgain[row] = answer?.AskAgain ?? false;
  }

  /// <summary>
  /// Turns the names in the files of each minnex item into persons: face regions and tagged persons by
  /// minnex item number, through merges. A name no person stands for adds nothing. A name enters only the kind of whom
  /// it names: a person's region names a person's face, a pet's region an animal face of any detected species
  /// (<see cref="FaceOwnership.MatchRegions"/>), and a tag puts either in the photo.
  /// </summary>
  private void ResolveEmbeddedNames(IReadOnlyDictionary<string, EmbeddedItemNames> embedded, IReadOnlyDictionary<string, string> personsByName)
  {
    int PersonOf(string name) =>
        personsByName.TryGetValue(EmbeddedPersonNames.Key(name), out var personId) && PersonOrdinal(personId) is var person and >= 0 && (Person(person) is not { IsPet: true } pet || pet.Exists) ? person : -1;
    foreach (var (itemId, names) in embedded)
    {
      if (!Items.TryGet(itemId, out var item) || item >= Names.Length)
      {
        continue;
      }

      var regions = new List<MetadataFaceRegion>();
      if (names.Regions.Exists(region => region.Source is OsxPhotosJson.NameSource or OsxPhotosJson.PetNameSource))
      {
        AppleNamedItems.Add(item);
      }

      foreach (var region in names.Regions)
      {
        if (region.Name is { } regionName && PersonOf(regionName) is var person and >= 0 && region.Box is { } box)
        {
          regions.Add(new MetadataFaceRegion(person, (float)box.CenterX, (float)box.CenterY, (float)box.Width, (float)box.Height));
        }
      }

      var tagged = names.Tagged.Select(PersonOf).Where(person => person >= 0).Distinct().ToArray();
      if (regions.Count > 0 || tagged.Length > 0)
      {
        EmbeddedNames[item] = new FaceItemNames(regions.Count > 0 ? regions.ToArray() : null, tagged.Length > 0 ? tagged : null);
      }
    }
  }

  /// <summary>
  /// Where the name of a face from the files comes from, as a person is told of it: Apple Photos when the face region is
  /// the one an osxphotos record gave, else null (the photo file).
  /// </summary>
  public string? NamedFrom(int item, FaceOwnerSource source) =>
      source == FaceOwnerSource.Metadata && AppleNamedItems.Contains(item) ? "Apple Photos" : null;

  /// <summary>The names of a minnex item: the face regions and tagged persons of its files, and the persons of the faces the user drew in it, by their answers.</summary>
  public FaceItemNames NamesOf(int item, IReadOnlyDictionary<string, FaceAnswerRow> answers)
  {
    var embedded = EmbeddedNames.GetValueOrDefault(item);
    if (!DrawnFaces.TryGetValue(item, out var drawn))
    {
      return embedded;
    }

    var persons = new List<int>();
    foreach (var face in drawn)
    {
      if (answers.TryGetValue(face.FaceId, out var answer) && answer.Answer == "person" && PersonOrdinal(answer.PersonId) is var person and >= 0 && !persons.Contains(person))
      {
        persons.Add(person);
      }
    }

    return persons.Count == 0 ? embedded : embedded with { ManualFacePersons = persons.ToArray() };
  }

  /// <summary>
  /// Recomputes the fits of persons whose faces changed since their last fit (a face whose owner is
  /// another person than at its last fit marks both persons), and of <paramref name="alsoPersons"/>.
  /// </summary>
  public void UpdateFits(IEnumerable<int>? alsoPersons = null)
  {
    var owner = Session.Owner;
    var dirty = new HashSet<int>(alsoPersons ?? Array.Empty<int>());
    for (var row = 0; row < owner.Length; row++)
    {
      if (owner[row] != FitOwner[row])
      {
        if (owner[row] >= 0)
        {
          dirty.Add(owner[row]);
        }

        if (FitOwner[row] >= 0)
        {
          dirty.Add(FitOwner[row]);
        }

        if (owner[row] < 0)
        {
          Fits[row] = null;
          FitOwner[row] = -1;
        }
      }
    }

    if (dirty.Count == 0)
    {
      return;
    }

    var facesOf = new Dictionary<int, List<int>>();
    for (var row = 0; row < owner.Length; row++)
    {
      if (owner[row] >= 0 && dirty.Contains(owner[row]))
      {
        if (!facesOf.TryGetValue(owner[row], out var list))
        {
          list = new List<int>();
          facesOf[owner[row]] = list;
        }

        list.Add(row);
      }
    }

    foreach (var (person, faces) in facesOf)
    {
      foreach (var fit in PersonFaceReview.FitOf(Session, person, faces))
      {
        Fits[fit.Face] = new StoredFit(fit.Likeness, fit.OtherPerson, fit.OtherLikeness, fit.Band);
        FitOwner[fit.Face] = person;
      }
    }
  }
}
