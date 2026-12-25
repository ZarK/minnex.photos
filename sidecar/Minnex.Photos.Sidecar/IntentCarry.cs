using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Runtime;
using Minnex.Photos.Sidecar.People;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Carries user intent through identity events (user intent 4.9). A split gives the new minnex
/// item a copy of every minnex item field; a merge carries the retired item's intent field by
/// field. Every carried value is a change with actor <c>engine</c> in the change set of the event,
/// so it shows in history and can be put back. Faces are asked about once per photo: after a merge
/// or a join, the faces found on the minnex item's other files fold into the faces of the file it
/// shows.
/// </summary>
internal static class IntentCarry
{
  /// <summary>Two face embeddings this alike are one face found again on a crop of the picture.</summary>
  public const float SameFaceCosine = 0.8f;

  /// <summary>The fields a merge keeps when either minnex item had one.</summary>
  private static readonly string[] KeptWhenEither = { "time_rejection", "place_rejection", "stack_cover", "export", "collage", "collage_rejection", "scan", "scan_rejection", IntentRouteCommands.ExclusionField };

  /// <summary>Sensitivity overrides from the strictest down: in a merge Sensitive wins over Not sensitive.</summary>
  private static readonly string[] Strictness = { "sensitive", "not_sensitive" };

  /// <summary>
  /// The minnex item keys with a user value: capture time, rejections, place, route placements and
  /// exclusions, title, caption, keywords, sensitivity, export, collage, deferrals, stack cover and
  /// canonical choice.
  /// </summary>
  public static IReadOnlyList<IntentKey> MinnexItemKeys(IntentSqlContext ctx, string minnexItemId)
  {
    var command = ctx.Command("""
        SELECT 'capture_time' FROM item_capture_time_intent WHERE minnex_item_id = $id
        UNION ALL SELECT 'time_rejection' FROM item_time_rejections WHERE minnex_item_id = $id
        UNION ALL SELECT 'place' FROM item_place_intent WHERE minnex_item_id = $id
        UNION ALL SELECT 'place_rejection' FROM item_place_rejections WHERE minnex_item_id = $id
        UNION ALL SELECT 'route_placement' FROM item_route_intent WHERE minnex_item_id = $id AND kind = 'placed'
        UNION ALL SELECT 'route_exclusion:' || activity_id FROM item_route_intent WHERE minnex_item_id = $id AND kind = 'excluded'
        UNION ALL SELECT field FROM item_text_intent WHERE minnex_item_id = $id
        UNION ALL SELECT 'keyword:' || keyword_key FROM media_keywords WHERE minnex_item_id = $id AND source = 'user'
        UNION ALL SELECT 'sensitivity' FROM sensitive_content_overrides WHERE minnex_item_id = $id
        UNION ALL SELECT 'export' FROM item_export_intent WHERE minnex_item_id = $id
        UNION ALL SELECT 'favorite' FROM item_favorite_intent WHERE minnex_item_id = $id
        UNION ALL SELECT 'collage' FROM item_collage_intent WHERE minnex_item_id = $id
        UNION ALL SELECT 'collage_rejection' FROM item_collage_rejections WHERE minnex_item_id = $id
        UNION ALL SELECT 'scan' FROM item_scan_intent WHERE minnex_item_id = $id
        UNION ALL SELECT 'scan_rejection' FROM item_scan_rejections WHERE minnex_item_id = $id
        UNION ALL SELECT 'deferral:' || room FROM item_deferrals WHERE minnex_item_id = $id
        UNION ALL SELECT 'stack_cover' FROM stack_cover_choices WHERE minnex_item_id = $id
        UNION ALL SELECT 'canonical_copy' FROM minnex_item_canonical_choices WHERE minnex_item_id = $id;
        """);
    command.Parameters.AddWithValue("$id", minnexItemId);
    var keys = new List<IntentKey>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      keys.Add(IntentKey.Of(IntentTargetKind.MinnexItem, minnexItemId, reader.GetString(0)));
    }

    return keys;
  }

  /// <summary>The fixed albums a minnex item is in, with how it was added.</summary>
  public static IReadOnlyList<(string AlbumId, string AddedFrom)> AlbumsOf(IntentSqlContext ctx, string minnexItemId)
  {
    var command = ctx.Command("SELECT album_id, added_from FROM album_items WHERE minnex_item_id = $id ORDER BY album_id;");
    command.Parameters.AddWithValue("$id", minnexItemId);
    var albums = new List<(string, string)>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      albums.Add((reader.GetString(0), reader.GetString(1)));
    }

    return albums;
  }

  /// <summary>The pets a minnex item is a photo of.</summary>
  public static IReadOnlyList<string> PetsOf(IntentSqlContext ctx, string minnexItemId) =>
      Strings(ctx, "SELECT pet_id FROM pet_photos WHERE minnex_item_id = $id ORDER BY pet_id;", minnexItemId);

  /// <summary>
  /// What the user said of a minnex item about pets goes with it to the item it merged into or a copy of it split off: it
  /// is a photo of each pet it was put with. A merge also moves a pet's cover.
  /// </summary>
  private static void CarryPets(IntentWriteContext write, string fromMinnexItemId, string toMinnexItemId, bool cover)
  {
    foreach (var petId in PetsOf(write, fromMinnexItemId))
    {
      write.Set(IntentPetCommands.PhotoKey(petId, toMinnexItemId), new JsonObject(), minnexItemId: toMinnexItemId, personId: petId, actor: IntentActor.Engine);
    }

    if (cover)
    {
      foreach (var petId in Strings(write, "SELECT id FROM persons WHERE cover_minnex_item_id = $id ORDER BY id;", fromMinnexItemId))
      {
        write.Set(IntentKey.Of(IntentTargetKind.Person, petId, "cover"), JsonValue.Create(toMinnexItemId), minnexItemId: toMinnexItemId, personId: petId, actor: IntentActor.Engine);
      }
    }
  }

  /// <summary>
  /// The faces the user drew on a file copy follow it to the minnex item it moved to, each a change with actor engine,
  /// so the drawing's history still holds its value.
  /// </summary>
  public static void MoveDrawnFaces(IntentWriteContext write, string fileCopyId, string minnexItemId)
  {
    var command = write.Command("SELECT id FROM faces WHERE file_copy_id = $fileCopyId AND detection_source = 'manual' AND minnex_item_id IS NOT $item ORDER BY id;");
    command.Parameters.AddWithValue("$fileCopyId", fileCopyId);
    command.Parameters.AddWithValue("$item", minnexItemId);
    var drawn = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        drawn.Add(reader.GetString(0));
      }
    }

    foreach (var faceId in drawn)
    {
      var key = IntentKey.Of(IntentTargetKind.Face, faceId, "drawn");
      if (write.ReadNode(key) is JsonObject value)
      {
        value["minnexItemId"] = minnexItemId;
        write.Set(key, value, minnexItemId: minnexItemId, actor: IntentActor.Engine);
      }
    }
  }

  /// <summary>
  /// "Not the same photo" makes two photos of one, and neither asks again about a face the photo answered. The faces
  /// the photo shows hold its answers: each face found on the moved file that is the same face (matched as a fold
  /// matches them) receives that face's answer where it has none, the persons it is not and the faces it is kept apart
  /// from, each a change with actor engine. When the moved file is the one the photo showed, its faces take their
  /// answers along, and the faces found on the file the photo now holds as its canonical copy receive them the same
  /// way, so the face found again when that photo is detected keeps the answer.
  /// </summary>
  public static void CopyFacesToSplit(IntentWriteContext write, string fromMinnexItemId, string newMinnexItemId)
  {
    var detection = write.Command("SELECT revision_id FROM face_detections WHERE minnex_item_id = $id AND state IN ('detected', 'no_faces');");
    detection.Parameters.AddWithValue("$id", fromMinnexItemId);
    if (detection.ExecuteScalar() is not string revisionId)
    {
      return;
    }

    var stayed = FoldFaces(write, fromMinnexItemId);
    var moved = FoldFaces(write, newMinnexItemId);
    var shown = stayed.Where(face => face.RevisionId == revisionId && face.State == FaceSchema.StateCurrent).ToArray();
    if (shown.Length > 0)
    {
      CopyFaceIntent(write, newMinnexItemId, MatchCopyFaces(moved, shown));
      return;
    }

    var movedShown = moved.Where(face => face.RevisionId == revisionId && face.State == FaceSchema.StateCurrent).ToArray();
    var canonical = write.Command("""
        SELECT c.active_revision_id FROM minnex_items AS m JOIN file_copies AS c ON c.id = m.canonical_file_copy_id WHERE m.id = $id;
        """);
    canonical.Parameters.AddWithValue("$id", fromMinnexItemId);
    if (movedShown.Length > 0 && canonical.ExecuteScalar() is string canonicalRevision)
    {
      CopyFaceIntent(write, fromMinnexItemId, MatchCopyFaces(stayed.Where(face => face.RevisionId == canonicalRevision).ToArray(), movedShown));
    }
  }

  /// <summary>
  /// Gives each face the answer, the persons it is not and the faces it is kept apart from of the same face it was
  /// matched with, where it has none of its own, each a change with actor engine for the minnex item that holds it.
  /// </summary>
  private static void CopyFaceIntent(IntentWriteContext write, string minnexItemId, IReadOnlyDictionary<string, string> sameFace)
  {
    var counterpart = sameFace.ToDictionary(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal);
    foreach (var (faceId, fromId) in sameFace)
    {
      var answerKey = IntentKey.Of(IntentTargetKind.Face, faceId, "answer");
      var answer = write.ReadNode(IntentKey.Of(IntentTargetKind.Face, fromId, "answer"));
      if (answer is not null && write.ReadNode(answerKey)?["answer"] is null)
      {
        write.Set(answerKey, answer.DeepClone(), minnexItemId: minnexItemId, personId: answer["personId"]?.GetValue<string>(), actor: IntentActor.Engine);
      }

      var faceIs = write.ReadNode(answerKey) is { } own && own["answer"]?.GetValue<string>() == "person" ? own["personId"]?.GetValue<string>() : null;
      foreach (var personId in Strings(write, "SELECT person_id FROM face_person_rejections WHERE face_id = $id ORDER BY person_id;", fromId))
      {
        var rejection = IntentKey.Of(IntentTargetKind.Face, faceId, "rejection:" + personId);
        if (personId != faceIs && write.Read(rejection) is null)
        {
          write.Set(rejection, new JsonObject(), minnexItemId: minnexItemId, personId: personId, actor: IntentActor.Engine);
        }
      }

      var others = Strings(write, """
          SELECT face_b_id FROM face_pairs_apart WHERE face_a_id = $id
          UNION SELECT face_a_id FROM face_pairs_apart WHERE face_b_id = $id
          ORDER BY 1;
          """, fromId);
      foreach (var other in others.Select(other => counterpart.GetValueOrDefault(other) ?? other).Where(other => other != faceId))
      {
        var pair = IntentKey.Pair(IntentTargetKind.FacePair, faceId, other, "apart");
        if (write.Read(pair) is null)
        {
          write.Set(pair, new JsonObject(), minnexItemId: minnexItemId, actor: IntentActor.Engine);
        }
      }
    }
  }

  /// <summary>
  /// "Not the same photo": the new minnex item receives a copy of every minnex item field and
  /// album membership of the one it was split from. A canonical choice is not copied: it names a
  /// file copy of the original item.
  /// </summary>
  public static void CopyToSplit(IntentWriteContext write, string fromMinnexItemId, string newMinnexItemId)
  {
    foreach (var key in MinnexItemKeys(write, fromMinnexItemId))
    {
      if (key.Field == "canonical_copy")
      {
        continue;
      }

      write.Set(key with { TargetId = newMinnexItemId }, write.ReadNode(key), minnexItemId: newMinnexItemId, actor: IntentActor.Engine);
    }

    foreach (var (albumId, addedFrom) in AlbumsOf(write, fromMinnexItemId))
    {
      write.Set(new IntentKey(IntentTargetKind.Album, albumId, newMinnexItemId, "item"), new JsonObject { ["addedFrom"] = addedFrom }, minnexItemId: newMinnexItemId, actor: IntentActor.Engine);
    }

    CarryPets(write, fromMinnexItemId, newMinnexItemId, cover: false);
  }

  /// <summary>
  /// Carries the intent of a retired minnex item to the one it merged into. The history rows of
  /// the retired item are re-pointed to the surviving item, so its history shows them too.
  /// Returns the values of the surviving item that a carried value displaced.
  /// </summary>
  public static IReadOnlyList<(IntentKey Key, string Value)> Merge(IntentWriteContext write, IIntentTargets targets, string survivorId, string retiredId)
  {
    var displaced = new List<(IntentKey, string)>();
    foreach (var retiredKey in MinnexItemKeys(write, retiredId))
    {
      var survivorKey = retiredKey with { TargetId = survivorId };
      var carried = write.Read(retiredKey);
      var kept = write.Read(survivorKey);
      if (carried is null || carried == kept)
      {
        continue;
      }

      var carry = kept is null
          ? CarriesWhenAlone(write, targets, survivorId, retiredKey, carried)
          : Wins(write, targets, retiredKey, carried, survivorKey, kept);
      if (!carry)
      {
        continue;
      }

      if (kept is not null)
      {
        displaced.Add((survivorKey, kept));
      }

      write.Set(survivorKey, JsonNode.Parse(carried), minnexItemId: survivorId, actor: IntentActor.Engine);
    }

    var survivorAlbums = AlbumsOf(write, survivorId).Select(album => album.AlbumId).ToHashSet(StringComparer.Ordinal);
    foreach (var (albumId, addedFrom) in AlbumsOf(write, retiredId).Where(album => !survivorAlbums.Contains(album.AlbumId)))
    {
      write.Set(new IntentKey(IntentTargetKind.Album, albumId, survivorId, "item"), new JsonObject { ["addedFrom"] = addedFrom }, minnexItemId: survivorId, actor: IntentActor.Engine);
    }

    CarryPets(write, retiredId, survivorId, cover: true);
    IntentDerivativeCommands.CarryToSurvivor(write, retiredId, survivorId);

    var repoint = write.Command("UPDATE intent_changes SET minnex_item_id = $survivor WHERE minnex_item_id = $retired;");
    repoint.Parameters.AddWithValue("$survivor", survivorId);
    repoint.Parameters.AddWithValue("$retired", retiredId);
    repoint.ExecuteNonQuery();
    FoldCopyFaces(write, survivorId);
    write.Touch(survivorId, null);
    return displaced;
  }

  /// <summary>
  /// Faces are asked about once per photo: a minnex item's faces are those found on its detection revision, the
  /// file it shows, and those the user drew. A face found on another file copy of it folds into the shown face it
  /// matches. The faces of each other file are turned the quarter turn that fits the shown faces best, then matched
  /// one to one, best first: a box overlap of 0.5 or more (the same face found again), else embeddings 0.8 or more
  /// alike (a crop). A matched copy face's answer, the persons it is not, the faces it is kept apart from and a
  /// person's portrait move to the shown face where the shown face has none of its own, each a change with actor
  /// engine, and the copy keeps none of them; an answer naming a person the shown face is not stays with the copy
  /// face. A copy face without a match keeps its intent. Either way it is no
  /// longer current: it becomes lost, without what was derived from it. A drawn face is never folded, and nothing is
  /// folded before the faces of the minnex item's file were found: a detection that could not read the picture keeps
  /// every face as it is. Returns how many faces stopped being current.
  /// </summary>
  public static int FoldCopyFaces(IntentWriteContext write, string minnexItemId)
  {
    var detection = write.Command("SELECT revision_id FROM face_detections WHERE minnex_item_id = $id AND state IN ('detected', 'no_faces');");
    detection.Parameters.AddWithValue("$id", minnexItemId);
    if (detection.ExecuteScalar() is not string revisionId)
    {
      return 0;
    }

    var faces = FoldFaces(write, minnexItemId);
    var copies = faces.Where(face => face.RevisionId != revisionId).ToArray();
    if (copies.Length == 0)
    {
      return 0;
    }

    var shown = faces.Where(face => face.RevisionId == revisionId && face.State == FaceSchema.StateCurrent).ToArray();
    var foldedInto = MatchCopyFaces(copies, shown);
    foreach (var copy in copies)
    {
      if (foldedInto.TryGetValue(copy.Id, out var target))
      {
        MoveFaceIntent(write, minnexItemId, copy.Id, target);
      }
    }

    KeepApartThroughFolds(write, minnexItemId, foldedInto);
    using var command = write.Connection.CreateCommand();
    command.Transaction = write.Transaction;
    var lost = 0;
    foreach (var copy in copies.Where(copy => copy.State == FaceSchema.StateCurrent || copy.MinnexItemId != minnexItemId))
    {
      FaceRecords.Execute(
          command,
          "UPDATE faces SET state = 'lost', minnex_item_id = $item, updated_at = $now WHERE ordinal = $ordinal;",
          ("$item", minnexItemId),
          ("$now", write.Now),
          ("$ordinal", copy.Ordinal));
      if (copy.State == FaceSchema.StateCurrent)
      {
        FaceRecords.ForgetDerived(command, copy.Ordinal, copy.Id);
        lost++;
      }
    }

    return lost;
  }

  /// <summary>
  /// Folds nested auto-detected animal faces of one minnex item (such as a cat's head box inside its full-body box
  /// left by older animal detection) into the surviving enclosing boxes chosen by
  /// <see cref="AnimalDetector.SuppressNonMaxima(IReadOnlyList{AnimalDetection}, float)"/>. Any user answer,
  /// rejection, keep-apart pair or portrait on a folded box moves to its surviving box via
  /// <see cref="MoveFaceIntent"/>; a folded box left with no intent is deleted, and one keeping a conflicting answer
  /// becomes lost without derived data. Drawn faces are never folded. Updates <c>pet_detections.crop_count</c> to the
  /// remaining current auto animal faces and returns how many faces were folded.
  /// </summary>
  public static int FoldNestedAnimalFaces(IntentWriteContext write, string minnexItemId)
  {
    var faces = CurrentAutoAnimalFaces(write, minnexItemId);
    if (faces.Count < 2)
    {
      return 0;
    }

    var nmsThreshold = new AnimalDetectionOptions().NmsThreshold;
    var detections = new AnimalDetection[faces.Count];
    var faceByDetection = new Dictionary<AnimalDetection, StoredAnimalFace>(ReferenceEqualityComparer.Instance);
    for (var i = 0; i < faces.Count; i++)
    {
      var face = faces[i];
      var species = string.Equals(face.Species, "dog", StringComparison.OrdinalIgnoreCase) ? AnimalSpecies.Dog : AnimalSpecies.Cat;
      var box = ToAnimalBox(face.Box);
      var detection = new AnimalDetection(species, face.Score, box);
      detections[i] = detection;
      faceByDetection[detection] = face;
    }

    var keptDetections = AnimalDetector.SuppressNonMaxima(detections, nmsThreshold);
    if (keptDetections.Count >= faces.Count)
    {
      return 0;
    }

    var keptSet = new HashSet<AnimalDetection>(keptDetections, ReferenceEqualityComparer.Instance);
    var foldedInto = new Dictionary<string, string>(StringComparer.Ordinal);
    var droppedFaces = new List<StoredAnimalFace>();
    for (var i = 0; i < detections.Length; i++)
    {
      var detection = detections[i];
      if (keptSet.Contains(detection))
      {
        continue;
      }

      var dropped = faces[i];
      droppedFaces.Add(dropped);
      var survivor = BestSurvivingAnimal(detection, dropped.Box, keptDetections, faceByDetection, nmsThreshold);
      if (survivor is not null)
      {
        foldedInto[dropped.Id] = survivor.Id;
        MoveFaceIntent(write, minnexItemId, dropped.Id, survivor.Id);
      }
    }

    KeepApartThroughFolds(write, minnexItemId, foldedInto);
    using var command = write.Connection.CreateCommand();
    command.Transaction = write.Transaction;
    foreach (var dropped in droppedFaces)
    {
      if (FaceRecords.HasIntent(command, dropped.Id))
      {
        FaceRecords.Execute(
            command,
            "UPDATE faces SET state = 'lost', minnex_item_id = $item, updated_at = $now WHERE ordinal = $ordinal;",
            ("$item", minnexItemId),
            ("$now", write.Now),
            ("$ordinal", dropped.Ordinal));
        FaceRecords.ForgetDerived(command, dropped.Ordinal, dropped.Id);
      }
      else
      {
        FaceRecords.Delete(command, dropped.Ordinal, dropped.Id);
      }
    }

    FaceRecords.Execute(
        command,
        """
        UPDATE pet_detections
        SET crop_count = (SELECT COUNT(*) FROM faces
                          WHERE (minnex_item_id = $item OR minnex_item_id IN (SELECT alias_id FROM minnex_item_aliases WHERE minnex_item_id = $item))
                            AND kind = 'animal' AND detection_source = 'auto' AND state = 'current')
        WHERE minnex_item_id = $item AND state = 'detected';
        """,
        ("$item", minnexItemId));
    return droppedFaces.Count;
  }

  private static StoredAnimalFace? BestSurvivingAnimal(
      AnimalDetection dropped,
      FaceBox droppedBox,
      IReadOnlyList<AnimalDetection> kept,
      IReadOnlyDictionary<AnimalDetection, StoredAnimalFace> faceByDetection,
      float nmsThreshold)
  {
    StoredAnimalFace? best = null;
    var bestSameSpecies = false;
    var bestScore = -1d;
    foreach (var candidate in kept)
    {
      var survivor = faceByDetection[candidate];
      var sameSpecies = candidate.Species == dropped.Species;
      var iou = droppedBox.IntersectionOverUnion(survivor.Box);
      var inside = AnimalDetector.Containment(dropped.Box, candidate.Box);
      var encloses = AnimalDetector.Containment(candidate.Box, dropped.Box);
      var maxContain = Math.Max(inside, encloses);
      var matches = sameSpecies
          ? iou > nmsThreshold || maxContain >= AnimalDetector.NestedContainment
          : iou > AnimalDetector.CrossSpeciesOverlap || maxContain >= AnimalDetector.CrossSpeciesNestedContainment;
      if (!matches)
      {
        continue;
      }

      var score = Math.Max(maxContain, iou);
      if (best is null || (sameSpecies && !bestSameSpecies) || (sameSpecies == bestSameSpecies && score > bestScore))
      {
        best = survivor;
        bestSameSpecies = sameSpecies;
        bestScore = score;
      }
    }

    return best;
  }

  private static AnimalBox ToAnimalBox(FaceBox box) =>
      new((float)(box.CenterX - (box.Width / 2)), (float)(box.CenterY - (box.Height / 2)), (float)box.Width, (float)box.Height);

  private static List<StoredAnimalFace> CurrentAutoAnimalFaces(IntentWriteContext write, string minnexItemId)
  {
    var command = write.Command("""
        SELECT ordinal, id, minnex_item_id, species, COALESCE(score, 0.5), box_x, box_y, box_w, box_h
        FROM faces
        WHERE (minnex_item_id = $id OR minnex_item_id IN (SELECT alias_id FROM minnex_item_aliases WHERE minnex_item_id = $id))
          AND kind = 'animal' AND detection_source = 'auto' AND state = 'current'
        ORDER BY ordinal;
        """);
    command.Parameters.AddWithValue("$id", minnexItemId);
    var faces = new List<StoredAnimalFace>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      faces.Add(new StoredAnimalFace(
          reader.GetInt64(0),
          reader.GetString(1),
          reader.GetString(2),
          reader.IsDBNull(3) ? null : reader.GetString(3),
          (float)reader.GetDouble(4),
          new FaceBox(reader.GetDouble(5), reader.GetDouble(6), reader.GetDouble(7), reader.GetDouble(8))));
    }

    return faces;
  }

  private sealed record StoredAnimalFace(long Ordinal, string Id, string MinnexItemId, string? Species, float Score, FaceBox Box);

  /// <summary>Each matched copy face and the shown face it folds into, one to one per file, best match first.</summary>
  private static Dictionary<string, string> MatchCopyFaces(IReadOnlyList<FoldFace> copies, IReadOnlyList<FoldFace> shown)
  {
    var foldedInto = new Dictionary<string, string>(StringComparer.Ordinal);
    var shownBoxes = shown.Select(face => face.Box).ToArray();
    foreach (var file in copies.GroupBy(face => face.RevisionId ?? string.Empty, StringComparer.Ordinal))
    {
      var members = file.ToArray();
      var turn = FaceIdentity.BestTurn(members.Select(face => face.Box).ToArray(), shownBoxes);
      var pairs = new List<(int Tier, double Likeness, int Copy, int Shown)>();
      for (var c = 0; c < members.Length; c++)
      {
        var box = members[c].Box.TurnClockwise(turn);
        for (var s = 0; s < shown.Count; s++)
        {
          var overlap = box.IntersectionOverUnion(shown[s].Box);
          if (overlap >= FaceLearningSession.SameFaceOverlap)
          {
            pairs.Add((0, overlap, c, s));
          }
          else if (Likeness(members[c], shown[s]) is { } cosine && cosine >= SameFaceCosine)
          {
            pairs.Add((1, cosine, c, s));
          }
        }
      }

      var copyTaken = new bool[members.Length];
      var shownTaken = new bool[shown.Count];
      foreach (var pair in pairs.OrderBy(pair => pair.Tier).ThenByDescending(pair => pair.Likeness).ThenBy(pair => pair.Copy).ThenBy(pair => pair.Shown))
      {
        if (copyTaken[pair.Copy] || shownTaken[pair.Shown])
        {
          continue;
        }

        copyTaken[pair.Copy] = true;
        shownTaken[pair.Shown] = true;
        foldedInto[members[pair.Copy].Id] = shown[pair.Shown].Id;
      }
    }

    return foldedInto;
  }

  private static float? Likeness(FoldFace first, FoldFace second) =>
      first.Embedding is { } a && second.Embedding is { } b && a.Length == b.Length && first.EmbeddingModel == second.EmbeddingModel
          ? FaceEmbedder.Cosine(a, b)
          : null;

  /// <summary>
  /// Moves the answer, the persons it is not and a portrait from a copy face to the shown face it folds into. The
  /// shown face keeps an answer of its own; a face only asked about again has none. A copy face named as a person the
  /// shown face is not keeps its answer, and is shown with it.
  /// </summary>
  private static void MoveFaceIntent(IntentWriteContext write, string minnexItemId, string copyId, string shownId)
  {
    var copyAnswer = IntentKey.Of(IntentTargetKind.Face, copyId, "answer");
    var shownAnswer = IntentKey.Of(IntentTargetKind.Face, shownId, "answer");
    if (write.ReadNode(copyAnswer) is { } answer)
    {
      var answeredPerson = answer["personId"]?.GetValue<string>();
      var named = answer["answer"]?.GetValue<string>() == "person" ? answeredPerson : null;
      if (named is null || write.Read(IntentKey.Of(IntentTargetKind.Face, shownId, "rejection:" + named)) is null)
      {
        var own = write.ReadNode(shownAnswer);
        if (own is null || (own["answer"] is null && answer["answer"] is not null))
        {
          write.Set(shownAnswer, answer.DeepClone(), minnexItemId: minnexItemId, personId: answeredPerson, actor: IntentActor.Engine);
        }

        write.Set(copyAnswer, null, minnexItemId: minnexItemId, personId: answeredPerson, actor: IntentActor.Engine);
      }
    }

    var shownIs = write.ReadNode(shownAnswer) is { } kept && kept["answer"]?.GetValue<string>() == "person" ? kept["personId"]?.GetValue<string>() : null;
    foreach (var personId in Strings(write, "SELECT person_id FROM face_person_rejections WHERE face_id = $id ORDER BY person_id;", copyId))
    {
      var shownRejection = IntentKey.Of(IntentTargetKind.Face, shownId, "rejection:" + personId);
      if (personId != shownIs && write.Read(shownRejection) is null)
      {
        write.Set(shownRejection, new JsonObject(), minnexItemId: minnexItemId, personId: personId, actor: IntentActor.Engine);
      }

      write.Set(IntentKey.Of(IntentTargetKind.Face, copyId, "rejection:" + personId), null, minnexItemId: minnexItemId, personId: personId, actor: IntentActor.Engine);
    }

    foreach (var personId in Strings(write, "SELECT id FROM persons WHERE portrait_face_id = $id ORDER BY id;", copyId))
    {
      write.Set(IntentKey.Of(IntentTargetKind.Person, personId, "portrait"), JsonValue.Create(shownId), personId: personId, actor: IntentActor.Engine);
    }
  }

  /// <summary>
  /// Re-keys every pair of faces kept apart that names a folded copy face through the faces they fold into; a pair
  /// that folds onto one face is dropped.
  /// </summary>
  private static void KeepApartThroughFolds(IntentWriteContext write, string minnexItemId, IReadOnlyDictionary<string, string> foldedInto)
  {
    if (foldedInto.Count == 0)
    {
      return;
    }

    var command = write.Command("""
        SELECT face_a_id, face_b_id FROM face_pairs_apart WHERE face_a_id IN (SELECT value FROM json_each($ids))
        UNION SELECT face_a_id, face_b_id FROM face_pairs_apart WHERE face_b_id IN (SELECT value FROM json_each($ids))
        ORDER BY 1, 2;
        """);
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(foldedInto.Keys));
    var pairs = new List<(string A, string B)>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        pairs.Add((reader.GetString(0), reader.GetString(1)));
      }
    }

    string Into(string faceId) => foldedInto.TryGetValue(faceId, out var target) ? target : faceId;
    foreach (var (a, b) in pairs)
    {
      var (x, y) = (Into(a), Into(b));
      if (x != y)
      {
        var moved = IntentKey.Pair(IntentTargetKind.FacePair, x, y, "apart");
        if (write.Read(moved) is null)
        {
          write.Set(moved, new JsonObject(), minnexItemId: minnexItemId, actor: IntentActor.Engine);
        }
      }

      write.Set(new IntentKey(IntentTargetKind.FacePair, a, b, "apart"), null, minnexItemId: minnexItemId, actor: IntentActor.Engine);
    }
  }

  /// <summary>The detected faces of a minnex item and of the ids merged into it, with their embeddings, in face order.</summary>
  private static IReadOnlyList<FoldFace> FoldFaces(IntentWriteContext write, string minnexItemId)
  {
    var command = write.Command("""
        SELECT f.ordinal, f.id, f.minnex_item_id, f.revision_id, f.state, f.box_x, f.box_y, f.box_w, f.box_h, e.model, e.vector
        FROM faces AS f
        LEFT JOIN face_embeddings AS e ON e.face_ordinal = f.ordinal
        WHERE (f.minnex_item_id = $id OR f.minnex_item_id IN (SELECT alias_id FROM minnex_item_aliases WHERE minnex_item_id = $id))
          AND f.detection_source = 'auto'
        ORDER BY f.ordinal;
        """);
    command.Parameters.AddWithValue("$id", minnexItemId);
    var faces = new List<FoldFace>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      faces.Add(new FoldFace(
          reader.GetInt64(0),
          reader.GetString(1),
          reader.GetString(2),
          reader.IsDBNull(3) ? null : reader.GetString(3),
          reader.GetString(4),
          new FaceBox(reader.GetDouble(5), reader.GetDouble(6), reader.GetDouble(7), reader.GetDouble(8)),
          reader.IsDBNull(9) ? null : reader.GetString(9),
          reader.IsDBNull(10) ? null : ((byte[])reader.GetValue(10)).Select(value => unchecked((sbyte)value)).ToArray()));
    }

    return faces;
  }

  private static IReadOnlyList<string> Strings(IntentSqlContext ctx, string sql, string id)
  {
    var command = ctx.Command(sql);
    command.Parameters.AddWithValue("$id", id);
    var values = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      values.Add(reader.GetString(0));
    }

    return values;
  }

  /// <summary>A detected face as the fold reads it.</summary>
  private sealed record FoldFace(long Ordinal, string Id, string MinnexItemId, string? RevisionId, string State, FaceBox Box, string? EmbeddingModel, sbyte[]? Embedding);

  /// <summary>A retired value with nothing on the surviving side is carried, except a canonical choice of a file copy the survivor does not hold.</summary>
  private static bool CarriesWhenAlone(IntentWriteContext write, IIntentTargets targets, string survivorId, IntentKey retiredKey, string carried)
  {
    if (retiredKey.Field != "canonical_copy")
    {
      return true;
    }

    var fileCopyId = JsonNode.Parse(carried)?["fileCopyId"]?.GetValue<string>();
    return fileCopyId is not null && targets.FileCopiesOf(write, survivorId).Any(copy => copy.Id == fileCopyId);
  }

  /// <summary>
  /// Whether the retired item's value replaces the surviving item's value: rejections, deferrals
  /// and a stack cover choice stay as they are; the stricter sensitivity override wins; for every
  /// other field (time, place, title, caption, canonical choice, each keyword)
  /// the most recent change wins.
  /// </summary>
  private static bool Wins(IntentWriteContext write, IIntentTargets targets, IntentKey retiredKey, string carried, IntentKey survivorKey, string kept)
  {
    var field = retiredKey.FieldName;
    if (KeptWhenEither.Contains(field) || field == "deferral")
    {
      return false;
    }

    if (field == "sensitivity")
    {
      var carriedRank = Array.IndexOf(Strictness, JsonNode.Parse(carried)?["state"]?.GetValue<string>());
      var keptRank = Array.IndexOf(Strictness, JsonNode.Parse(kept)?["state"]?.GetValue<string>());
      return carriedRank >= 0 && (keptRank < 0 || carriedRank < keptRank);
    }

    if (field == "canonical_copy" && !CarriesWhenAlone(write, targets, survivorKey.TargetId, retiredKey, carried))
    {
      return false;
    }

    return write.SetterRowId(retiredKey) > write.SetterRowId(survivorKey);
  }
}
