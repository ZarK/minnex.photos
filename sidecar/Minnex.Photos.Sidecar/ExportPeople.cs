using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar.People;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>One face or pet region an export writes into a file or its sidecar, as fractions of the picture as stored.</summary>
/// <param name="Name">The person or pet's name, or null for a region that names no one.</param>
/// <param name="Type"><see cref="ExportPeople.FaceType"/> or <see cref="ExportPeople.PetType"/>.</param>
internal sealed record ExportRegion(string? Name, string Type, double X, double Y, double W, double H);

/// <summary>The face and pet regions (named first) and boxless person/pet names an export writes for one file.</summary>
internal sealed record ExportFilePeople(IReadOnlyList<ExportRegion> Regions, IReadOnlyList<string> Names)
{
  public static readonly ExportFilePeople Empty = new([], []);
}

/// <summary>
/// Reads the named persons, named pets, face regions, animal face regions, and stored unnamed regions for exported
/// files from stored rows only, turning upright boxes back to each file's stored EXIF orientation.
/// </summary>
internal static class ExportPeople
{
  public const string FaceType = "Face";
  public const string PetType = "Pet";

  private const int ChunkSize = 2_000;

  /// <summary>
  /// The active named pets that receive a <see cref="PetType"/> region in at least one non-video file of
  /// <paramref name="exportId"/>.
  /// </summary>
  public static IReadOnlySet<string> PetsWithRegion(SqliteConnection connection, string exportId, MediaFormatCatalog? catalog = null)
  {
    ArgumentNullException.ThrowIfNull(connection);
    if (string.IsNullOrEmpty(exportId))
    {
      return new HashSet<string>(StringComparer.Ordinal);
    }

    var formats = catalog ?? MediaFormatCatalog.CreateDefault();
    var imageFiles = new List<(string MinnexItemId, string FileCopyId)>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT DISTINCT minnex_item_id, file_copy_id, file_name
          FROM export_files
          WHERE export_id = $export AND file_copy_id IS NOT NULL;
          """;
      command.Parameters.AddWithValue("$export", exportId);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        if (formats.Classify(reader.GetString(2))?.Entry.Kind == MediaFormatKind.Video)
        {
          continue;
        }

        imageFiles.Add((reader.GetString(0), reader.GetString(1)));
      }
    }

    return PetsWithRegion(connection, imageFiles);
  }

  /// <summary>
  /// The active named pets that receive a <see cref="PetType"/> region in at least one non-video exported file
  /// described by <paramref name="imageFiles"/>.
  /// </summary>
  public static IReadOnlySet<string> PetsWithRegion(SqliteConnection connection, IReadOnlyCollection<(string MinnexItemId, string FileCopyId)> imageFiles)
  {
    ArgumentNullException.ThrowIfNull(connection);
    var withRegion = new HashSet<string>(StringComparer.Ordinal);
    if (imageFiles.Count == 0)
    {
      return withRegion;
    }

    var activePets = ReadActiveNamedPets(connection);
    if (activePets.Count == 0)
    {
      return withRegion;
    }

    IReadOnlyDictionary<string, PersonRecord>? allPersons = null;
    Dictionary<string, string>? byName = null;

    foreach (var chunk in imageFiles.Distinct().Chunk(ChunkSize))
    {
      var copyIds = chunk.Select(file => file.FileCopyId).Distinct(StringComparer.Ordinal).ToArray();
      var revisionsByCopy = ReadActiveRevisions(connection, copyIds);
      var itemRevisions = new List<(string ItemId, string RevisionId)>();
      foreach (var (itemId, copyId) in chunk)
      {
        if (revisionsByCopy.TryGetValue(copyId, out var revisionId))
        {
          itemRevisions.Add((itemId, revisionId));
        }
      }

      if (itemRevisions.Count == 0)
      {
        continue;
      }

      var itemIds = itemRevisions.Select(pair => pair.ItemId).Distinct(StringComparer.Ordinal).ToArray();
      var petsByItem = ReadPetMembersByItem(connection, itemIds, activePets);
      if (petsByItem.Count == 0)
      {
        continue;
      }

      // Step 3: animal faces owned by an active named pet on the exported revision.
      var ownedAnimals = ReadOwnedAnimalFaces(connection, itemIds);
      foreach (var (itemId, revisionId) in itemRevisions)
      {
        if (!petsByItem.TryGetValue(itemId, out var itemPets))
        {
          continue;
        }

        if (ownedAnimals.TryGetValue((itemId, revisionId), out var owners))
        {
          foreach (var owner in owners)
          {
            if (itemPets.Contains(owner))
            {
              withRegion.Add(owner);
            }
          }
        }
      }

      // Step 4: boxed name regions in file_person_names resolving to a pet of the photo not yet found in Step 3.
      var revisionsToCheck = new HashSet<string>(StringComparer.Ordinal);
      foreach (var (itemId, revisionId) in itemRevisions)
      {
        if (petsByItem.TryGetValue(itemId, out var itemPets) && itemPets.Any(petId => !withRegion.Contains(petId)))
        {
          revisionsToCheck.Add(revisionId);
        }
      }

      if (revisionsToCheck.Count == 0)
      {
        continue;
      }

      var boxedNames = ReadNamedBoxedNamesByRevision(connection, revisionsToCheck);
      if (boxedNames.Count == 0)
      {
        continue;
      }

      allPersons ??= PeopleInputs.ReadPersons(connection);
      byName ??= EmbeddedPersonNames.PersonsByName(connection, allPersons);
      foreach (var (itemId, revisionId) in itemRevisions)
      {
        if (!petsByItem.TryGetValue(itemId, out var itemPets) || !boxedNames.TryGetValue(revisionId, out var names))
        {
          continue;
        }

        foreach (var name in names)
        {
          if (ResolvePersonId(name, allPersons, byName) is { } petId && itemPets.Contains(petId))
          {
            withRegion.Add(petId);
          }
        }
      }

      if (withRegion.Count == activePets.Count)
      {
        break;
      }
    }

    return withRegion;
  }

  /// <summary>
  /// The regions (named first, then unnamed when <paramref name="allRegions"/> is true) and boxless names to write for
  /// one exported file. Videos and derivative exports (<paramref name="fileCopyId"/> null) receive names only.
  /// </summary>
  public static ExportFilePeople Read(
      SqliteConnection connection,
      string minnexItemId,
      string? fileCopyId,
      bool video,
      bool allRegions,
      IReadOnlySet<string> petsWithRegion)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(petsWithRegion);

    var namedPersons = ReadNamedPersons(connection, minnexItemId);
    var namedPets = ReadNamedPets(connection, minnexItemId);
    var uprightRegions = new List<(string? Name, string Type, FaceBox Box)>();
    var personIdsWithRegion = new HashSet<string>(StringComparer.Ordinal);
    var petIdsWithRegion = new HashSet<string>(StringComparer.Ordinal);
    var orientation = 1;

    if (!video && fileCopyId is not null)
    {
      var (revisionId, storedOrientation) = ReadRevisionAndOrientation(connection, fileCopyId);
      orientation = storedOrientation;
      if (revisionId is not null)
      {
        var faces = ReadCurrentFaces(connection, minnexItemId, revisionId);
        IReadOnlyDictionary<string, PersonRecord>? allPersons = null;
        Dictionary<string, string>? byName = null;

        string? OwnerOf(FaceRow face)
        {
          if (face.OwnerPersonId is not null)
          {
            return face.OwnerPersonId;
          }

          if (face.DetectionSource == FaceSchema.DetectionSourceManual && face.Answer == "person" && face.AnswerPersonId is not null)
          {
            if (namedPersons.ContainsKey(face.AnswerPersonId) || namedPets.ContainsKey(face.AnswerPersonId))
            {
              return face.AnswerPersonId;
            }

            allPersons ??= PeopleInputs.ReadPersons(connection);
            return PeopleInputs.Resolve(allPersons, face.AnswerPersonId);
          }

          return null;
        }

        var emittedFaceIds = new HashSet<string>(StringComparer.Ordinal);
        var step1PersonIds = new HashSet<string>(StringComparer.Ordinal);

        // Step 1: named persons' detected or drawn faces on this revision.
        foreach (var face in faces)
        {
          if (face.Kind != FaceSchema.KindPerson)
          {
            continue;
          }

          var owner = OwnerOf(face);
          if (owner is not null && namedPersons.TryGetValue(owner, out var person))
          {
            uprightRegions.Add((person.Name, FaceType, face.Box));
            emittedFaceIds.Add(face.Id);
            step1PersonIds.Add(owner);
            personIdsWithRegion.Add(owner);
          }
        }

        var needStep2 = namedPersons.Values.Any(person => (person.Faced || person.UnmatchedRegion) && !step1PersonIds.Contains(person.Id));
        var step3PetIds = new HashSet<string>(StringComparer.Ordinal);

        // Read boxed file_person_names once if Steps 2, 4, or 7 may use them.
        List<BoxedFileNameRow>? boxedRows = null;
        List<BoxedFileNameRow> GetBoxedRows() => boxedRows ??= ReadBoxedFileNames(connection, revisionId);

        // Step 2: named persons with faced = 1 (or unmatched_region = 1) and no face from Step 1.
        if (needStep2)
        {
          var candidates = GetBoxedRows();
          if (candidates.Any(row => row.Name is not null && !EmbeddedPersonNames.IsPetSource(row.Source)))
          {
            allPersons ??= PeopleInputs.ReadPersons(connection);
            byName ??= EmbeddedPersonNames.PersonsByName(connection, allPersons);
            foreach (var row in candidates)
            {
              if (row.Name is null || EmbeddedPersonNames.IsPetSource(row.Source))
              {
                continue;
              }

              if (ResolvePersonId(row.Name, allPersons, byName) is { } personId
                  && namedPersons.TryGetValue(personId, out var person)
                  && (person.Faced || person.UnmatchedRegion)
                  && !step1PersonIds.Contains(personId))
              {
                uprightRegions.Add((person.Name, FaceType, row.Box));
                personIdsWithRegion.Add(personId);
              }
            }
          }
        }

        // Step 3: named pets' detected animal faces on this revision.
        foreach (var face in faces)
        {
          if (face.Kind != FaceSchema.KindAnimal)
          {
            continue;
          }

          var owner = OwnerOf(face);
          if (owner is not null && namedPets.TryGetValue(owner, out var petName))
          {
            uprightRegions.Add((petName, PetType, face.Box));
            emittedFaceIds.Add(face.Id);
            step3PetIds.Add(owner);
            petIdsWithRegion.Add(owner);
          }
        }

        // Step 4: named pets with no animal face from Step 3 (stored name region without a detected face).
        if (namedPets.Keys.Any(petId => !step3PetIds.Contains(petId)))
        {
          var candidates = GetBoxedRows();
          if (candidates.Any(row => row.Name is not null))
          {
            allPersons ??= PeopleInputs.ReadPersons(connection);
            byName ??= EmbeddedPersonNames.PersonsByName(connection, allPersons);
            foreach (var row in candidates)
            {
              if (row.Name is null)
              {
                continue;
              }

              if (ResolvePersonId(row.Name, allPersons, byName) is { } petId
                  && namedPets.TryGetValue(petId, out var petName)
                  && !step3PetIds.Contains(petId))
              {
                uprightRegions.Add((petName, PetType, row.Box));
                petIdsWithRegion.Add(petId);
              }
            }
          }
        }

        if (allRegions)
        {
          // Step 5: current person faces not emitted in Step 1 and not answered not_a_face.
          foreach (var face in faces)
          {
            if (face.Kind == FaceSchema.KindPerson && !emittedFaceIds.Contains(face.Id) && face.Answer != "not_a_face")
            {
              uprightRegions.Add((null, FaceType, face.Box));
            }
          }

          // Step 6: current animal faces not emitted in Step 3 and not answered not_a_face.
          foreach (var face in faces)
          {
            if (face.Kind == FaceSchema.KindAnimal && !emittedFaceIds.Contains(face.Id) && face.Answer != "not_a_face")
            {
              uprightRegions.Add((null, PetType, face.Box));
            }
          }

          // Step 7: stored unnamed regions overlapping no box of Steps 1-6 above FaceOwnership.RegionMatchOverlap.
          var existingBoxes = uprightRegions.Select(region => region.Box).ToArray();
          foreach (var row in GetBoxedRows())
          {
            if (row.Name is not null)
            {
              continue;
            }

            if (!OverlapsAny(existingBoxes, row.Box))
            {
              uprightRegions.Add((null, EmbeddedPersonNames.IsPetSource(row.Source) ? PetType : FaceType, row.Box));
            }
          }
        }
      }
    }

    // Step 8: turn every upright box back to the picture as stored.
    var regions = new List<ExportRegion>(uprightRegions.Count);
    foreach (var (name, type, box) in uprightRegions)
    {
      var stored = EmbeddedPersonNames.Stored(box, orientation);
      regions.Add(new ExportRegion(name, type, stored.CenterX, stored.CenterY, stored.Width, stored.Height));
    }

    // Boxless names: named persons without a region (sorted), then named pets without a region that are in petsWithRegion (sorted).
    var names = new List<string>();
    var seenNames = new HashSet<string>(StringComparer.Ordinal);
    foreach (var person in namedPersons.Values
        .Where(person => !personIdsWithRegion.Contains(person.Id))
        .OrderBy(person => person.Name, StringComparer.Ordinal))
    {
      if (seenNames.Add(EmbeddedPersonNames.Key(person.Name)))
      {
        names.Add(person.Name);
      }
    }

    foreach (var (petId, petName) in namedPets
        .Where(entry => !petIdsWithRegion.Contains(entry.Key) && petsWithRegion.Contains(entry.Key))
        .OrderBy(entry => entry.Value, StringComparer.Ordinal))
    {
      if (seenNames.Add(EmbeddedPersonNames.Key(petName)))
      {
        names.Add(petName);
      }
    }

    return regions.Count == 0 && names.Count == 0 ? ExportFilePeople.Empty : new ExportFilePeople(regions, names);
  }

  private static bool OverlapsAny(IReadOnlyList<FaceBox> boxes, FaceBox candidate)
  {
    foreach (var box in boxes)
    {
      var iou = FaceOwnership.IntersectionOverUnion(
          (float)box.CenterX, (float)box.CenterY, (float)box.Width, (float)box.Height,
          (float)candidate.CenterX, (float)candidate.CenterY, (float)candidate.Width, (float)candidate.Height);
      if (iou > FaceOwnership.RegionMatchOverlap)
      {
        return true;
      }
    }

    return false;
  }

  private static string? ResolvePersonId(string name, IReadOnlyDictionary<string, PersonRecord> allPersons, IReadOnlyDictionary<string, string> byName) =>
      byName.TryGetValue(EmbeddedPersonNames.Key(name), out var id) ? PeopleInputs.Resolve(allPersons, id) : null;

  private static HashSet<string> ReadActiveNamedPets(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT id FROM persons
        WHERE kind = 'pet'
          AND COALESCE(state, 'active') = 'active'
          AND merged_into_person_id IS NULL
          AND trim(COALESCE(name, '')) <> '';
        """;
    var pets = new HashSet<string>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      pets.Add(reader.GetString(0));
    }

    return pets;
  }

  private static Dictionary<string, string> ReadActiveRevisions(SqliteConnection connection, IReadOnlyList<string> fileCopyIds)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT fc.id, fc.active_revision_id
        FROM json_each($ids) AS wanted
        JOIN file_copies AS fc ON fc.id = wanted.value
        WHERE fc.active_revision_id IS NOT NULL;
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(fileCopyIds));
    var result = new Dictionary<string, string>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      result[reader.GetString(0)] = reader.GetString(1);
    }

    return result;
  }

  private static Dictionary<string, HashSet<string>> ReadPetMembersByItem(SqliteConnection connection, IReadOnlyList<string> itemIds, IReadOnlySet<string> activePets)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT ppm.minnex_item_id, ppm.pet_id
        FROM json_each($ids) AS wanted
        JOIN pet_photo_members AS ppm ON ppm.minnex_item_id = wanted.value;
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(itemIds));
    var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var petId = reader.GetString(1);
      if (!activePets.Contains(petId))
      {
        continue;
      }

      var itemId = reader.GetString(0);
      if (!result.TryGetValue(itemId, out var set))
      {
        result[itemId] = set = new HashSet<string>(StringComparer.Ordinal);
      }

      set.Add(petId);
    }

    return result;
  }

  private static Dictionary<(string ItemId, string RevisionId), List<string>> ReadOwnedAnimalFaces(SqliteConnection connection, IReadOnlyList<string> itemIds)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT f.minnex_item_id, f.revision_id,
               COALESCE(fp.owner_person_id, CASE WHEN f.detection_source = 'manual' AND fa.answer = 'person' THEN fa.person_id END) AS owner_id
        FROM json_each($ids) AS wanted
        JOIN faces AS f ON f.minnex_item_id = wanted.value
        LEFT JOIN face_people AS fp ON fp.face_id = f.id
        LEFT JOIN face_answers AS fa ON fa.face_id = f.id
        WHERE f.state = 'current' AND f.kind = 'animal' AND f.revision_id IS NOT NULL
          AND COALESCE(fp.owner_person_id, CASE WHEN f.detection_source = 'manual' AND fa.answer = 'person' THEN fa.person_id END) IS NOT NULL;
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(itemIds));
    var result = new Dictionary<(string, string), List<string>>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var key = (reader.GetString(0), reader.GetString(1));
      if (!result.TryGetValue(key, out var list))
      {
        result[key] = list = [];
      }

      list.Add(reader.GetString(2));
    }

    return result;
  }

  private static Dictionary<string, List<string>> ReadNamedBoxedNamesByRevision(SqliteConnection connection, IReadOnlyCollection<string> revisionIds)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT n.revision_id, n.name
        FROM json_each($ids) AS wanted
        JOIN file_person_names AS n ON n.revision_id = wanted.value
        WHERE n.name IS NOT NULL AND n.box_x IS NOT NULL AND n.box_y IS NOT NULL AND n.box_w IS NOT NULL AND n.box_h IS NOT NULL;
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(revisionIds));
    var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var revisionId = reader.GetString(0);
      if (!result.TryGetValue(revisionId, out var list))
      {
        result[revisionId] = list = [];
      }

      list.Add(reader.GetString(1));
    }

    return result;
  }

  private static Dictionary<string, NamedPersonRow> ReadNamedPersons(SqliteConnection connection, string minnexItemId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT p.id, trim(p.name), ip.faced, ip.unmatched_region
        FROM item_people AS ip
        JOIN persons AS p ON p.id = ip.person_id
        WHERE ip.minnex_item_id = $item
          AND p.kind IS NULL
          AND COALESCE(p.state, 'active') = 'active'
          AND p.merged_into_person_id IS NULL
          AND trim(COALESCE(p.name, '')) <> '';
        """;
    command.Parameters.AddWithValue("$item", minnexItemId);
    var result = new Dictionary<string, NamedPersonRow>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var id = reader.GetString(0);
      result[id] = new NamedPersonRow(id, reader.GetString(1), reader.GetInt64(2) == 1, reader.GetInt64(3) == 1);
    }

    return result;
  }

  private static Dictionary<string, string> ReadNamedPets(SqliteConnection connection, string minnexItemId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT p.id, trim(p.name)
        FROM pet_photo_members AS ppm
        JOIN persons AS p ON p.id = ppm.pet_id
        WHERE ppm.minnex_item_id = $item
          AND p.kind = 'pet'
          AND COALESCE(p.state, 'active') = 'active'
          AND p.merged_into_person_id IS NULL
          AND trim(COALESCE(p.name, '')) <> '';
        """;
    command.Parameters.AddWithValue("$item", minnexItemId);
    var result = new Dictionary<string, string>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      result[reader.GetString(0)] = reader.GetString(1);
    }

    return result;
  }

  private static (string? RevisionId, int Orientation) ReadRevisionAndOrientation(SqliteConnection connection, string fileCopyId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT fc.active_revision_id, COALESCE(fcr.orientation, 1)
        FROM file_copies AS fc
        LEFT JOIN file_copy_resolutions AS fcr ON fcr.revision_id = fc.active_revision_id
        WHERE fc.id = $copy;
        """;
    command.Parameters.AddWithValue("$copy", fileCopyId);
    using var reader = command.ExecuteReader();
    if (!reader.Read() || reader.IsDBNull(0))
    {
      return (null, 1);
    }

    return (reader.GetString(0), reader.GetInt32(1));
  }

  private static List<FaceRow> ReadCurrentFaces(SqliteConnection connection, string minnexItemId, string revisionId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT f.id, f.kind, f.detection_source, f.box_x, f.box_y, f.box_w, f.box_h,
               fp.owner_person_id, fa.answer, fa.person_id
        FROM faces AS f
        LEFT JOIN face_people AS fp ON fp.face_id = f.id
        LEFT JOIN face_answers AS fa ON fa.face_id = f.id
        WHERE f.minnex_item_id = $item AND f.state = 'current' AND f.revision_id = $revision
        ORDER BY f.ordinal;
        """;
    command.Parameters.AddWithValue("$item", minnexItemId);
    command.Parameters.AddWithValue("$revision", revisionId);
    var faces = new List<FaceRow>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      faces.Add(new FaceRow(
          reader.GetString(0),
          reader.GetString(1),
          reader.GetString(2),
          new FaceBox(reader.GetDouble(3), reader.GetDouble(4), reader.GetDouble(5), reader.GetDouble(6)),
          reader.IsDBNull(7) ? null : reader.GetString(7),
          reader.IsDBNull(8) ? null : reader.GetString(8),
          reader.IsDBNull(9) ? null : reader.GetString(9)));
    }

    return faces;
  }

  private static List<BoxedFileNameRow> ReadBoxedFileNames(SqliteConnection connection, string revisionId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT name, source, box_x, box_y, box_w, box_h
        FROM file_person_names
        WHERE revision_id = $revision AND box_x IS NOT NULL AND box_y IS NOT NULL AND box_w IS NOT NULL AND box_h IS NOT NULL
        ORDER BY seq;
        """;
    command.Parameters.AddWithValue("$revision", revisionId);
    var rows = new List<BoxedFileNameRow>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows.Add(new BoxedFileNameRow(
          reader.IsDBNull(0) ? null : reader.GetString(0),
          reader.GetString(1),
          new FaceBox(reader.GetDouble(2), reader.GetDouble(3), reader.GetDouble(4), reader.GetDouble(5))));
    }

    return rows;
  }

  private sealed record NamedPersonRow(string Id, string Name, bool Faced, bool UnmatchedRegion);

  private sealed record FaceRow(string Id, string Kind, string DetectionSource, FaceBox Box, string? OwnerPersonId, string? Answer, string? AnswerPersonId);

  private sealed record BoxedFileNameRow(string? Name, string Source, FaceBox Box);
}
