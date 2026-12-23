using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The face commands (engine contract 4.3.11): who a face is, that it is not someone, that it is
/// not a face, that the user does not know them, to ask about it again, that faces are not the same
/// person, a name for the faces of an unknown group, a face the user drew, and hiding a person's
/// photos. Answers attach to faces, never to groups: naming a group writes an answer for each face
/// in it at that moment. An answer given on a face covers its twins, unless the payload says
/// <c>twins: false</c> (the sheet of one photo answers for one face). Every change records the
/// minnex item the face is in, so the photo's history shows it.
/// </summary>
internal static class IntentFaceCommands
{
  private const string Answer = "answer";
  private const string Drawn = "drawn";
  private const string Apart = "apart";

  /// <summary><c>faces.assign</c> {personId}: the faces are the person.</summary>
  public static void Assign(IntentCommandContext c)
  {
    c.Payload.AllowOnly("personId", "twins");
    var faces = FaceTargets(c);
    var personId = FittingPerson(c, c.Payload.RequiredString("personId"), c.Payload.Field("personId"), faces);
    foreach (var face in faces)
    {
      Name(c, face, personId);
    }

    c.Label = $"{FaceCount(faces.Count)} named {PersonName(c, personId)}";
    c.Write.Queue(IntentWriteKind.FaceIntent);
  }

  /// <summary>
  /// <c>faces.takeAway</c> {personId, toPersonId?}: the faces are not the person. A face that is
  /// the person now (by answer, a name in the file or an automatic name) becomes nobody named here,
  /// or <c>toPersonId</c>; a face only suggested as the person keeps its answer.
  /// </summary>
  public static void TakeAway(IntentCommandContext c)
  {
    c.Payload.AllowOnly("personId", "toPersonId", "twins");
    var faces = FaceTargets(c);
    var personId = c.Person(c.Payload.RequiredString("personId"), c.Payload.Field("personId"), allowRemoved: true);
    var toPersonId = c.Payload.OptionalString("toPersonId") is { } to ? FittingPerson(c, to, c.Payload.Field("toPersonId"), faces) : null;
    if (toPersonId == personId)
    {
      throw new IntentValidationException(c.Payload.Field("toPersonId"), "A face cannot be moved to the person it is taken from.");
    }

    foreach (var face in faces)
    {
      c.Write.Set(IntentKey.Of(IntentTargetKind.Face, face.Id, "rejection:" + personId), new JsonObject(), minnexItemId: face.MinnexItemId, personId: personId);
      if (toPersonId is not null)
      {
        Name(c, face, toPersonId);
      }
      else if (OwnerNow(c, face.Id) == personId)
      {
        SetAnswer(c, face, new JsonObject { ["answer"] = "none" });
      }
    }

    c.Label = toPersonId is null
        ? $"{FaceCount(faces.Count)} taken from {PersonName(c, personId)}"
        : $"{FaceCount(faces.Count)} moved to {PersonName(c, toPersonId)}";
    c.Write.Queue(IntentWriteKind.FaceIntent);
  }

  /// <summary><c>faces.markNotFace</c>: the boxes hold no face.</summary>
  public static void MarkNotFace(IntentCommandContext c)
  {
    c.Payload.AllowOnly("twins");
    var faces = FaceTargets(c);
    foreach (var face in faces)
    {
      SetAnswer(c, face, new JsonObject { ["answer"] = "not_a_face" });
    }

    c.Label = faces.Count == 1 ? "Not a face" : $"{FaceCount(faces.Count)} marked not a face";
    c.Write.Queue(IntentWriteKind.FaceIntent);
  }

  /// <summary><c>faces.markStranger</c>: someone the user does not know; faces like them are set aside too.</summary>
  public static void MarkStranger(IntentCommandContext c)
  {
    c.Payload.AllowOnly("twins");
    var faces = FaceTargets(c);
    foreach (var face in faces)
    {
      SetAnswer(c, face, new JsonObject { ["answer"] = "set_aside" });
    }

    c.Label = $"{FaceCount(faces.Count)} set aside";
    c.Write.Queue(IntentWriteKind.FaceIntent);
  }

  /// <summary><c>faces.markKnown</c>: ask about the faces again; they are never set aside for looking like a stranger.</summary>
  public static void MarkKnown(IntentCommandContext c)
  {
    c.Payload.AllowOnly("twins");
    var faces = FaceTargets(c);
    foreach (var face in faces)
    {
      var value = c.Write.ReadNode(IntentKey.Of(IntentTargetKind.Face, face.Id, Answer)) as JsonObject ?? new JsonObject();
      if (value["answer"]?.GetValue<string>() == "set_aside")
      {
        value.Remove("answer");
      }

      value["askAgain"] = true;
      SetAnswer(c, face, value);
    }

    c.Label = $"{FaceCount(faces.Count)} will be asked about again";
    c.Write.Queue(IntentWriteKind.FaceIntent);
  }

  /// <summary><c>faces.keepApart</c>: two or more faces are not the same person; stored once per pair, both ways.</summary>
  public static void KeepApart(IntentCommandContext c)
  {
    c.Payload.AllowOnly("from");
    // With from: the target faces are not the person the from faces are, whatever they are to each other. One
    // command holds every pair, so a few wrong faces leave a large group in one step.
    if (c.Payload.OptionalStrings("from") is { } fromIds)
    {
      var chosen = FaceTargets(c, twins: false);
      var chosenIds = chosen.Select(face => face.Id).ToHashSet(StringComparer.Ordinal);
      var others = FacesById(c, fromIds, _ => c.Payload.Field("from")).Where(face => !chosenIds.Contains(face.Id)).ToList();
      if (others.Count == 0)
      {
        throw new IntentValidationException(c.Payload.Field("from"), "Name other faces to keep these apart from.");
      }

      foreach (var face in chosen)
      {
        foreach (var other in others)
        {
          c.Write.Set(IntentKey.Pair(IntentTargetKind.FacePair, face.Id, other.Id, Apart), new JsonObject(), minnexItemId: face.MinnexItemId);
        }
      }

      c.Label = $"{FaceCount(chosen.Count)} are not the same person as the rest";
      c.Write.Queue(IntentWriteKind.FaceIntent);
      return;
    }

    if (c.Targets.Count < 2)
    {
      throw new IntentValidationException("targets", "This command needs two or more faces.");
    }

    var faces = FaceTargets(c, twins: false);
    for (var a = 0; a < faces.Count; a++)
    {
      for (var b = a + 1; b < faces.Count; b++)
      {
        c.Write.Set(IntentKey.Pair(IntentTargetKind.FacePair, faces[a].Id, faces[b].Id, Apart), new JsonObject(), minnexItemId: faces[a].MinnexItemId);
      }
    }

    c.Label = $"{FaceCount(faces.Count)} are not the same person";
    c.Write.Queue(IntentWriteKind.FaceIntent);
  }

  /// <summary>
  /// <c>faces.nameGroup</c> {personId | none: true}: the target is an unknown group, named by the
  /// group's first face. Each free face in the group now gets the answer; nothing is stored against
  /// the group, whose faces change as it is formed again.
  /// </summary>
  public static void NameGroup(IntentCommandContext c)
  {
    c.Payload.AllowOnly("personId", "none", "twins");
    c.RequireTargetCount(1, "an unknown group");
    var none = c.Payload.OptionalBoolean("none") == true;
    string? personId = null;
    if (none == c.Payload.Has("personId"))
    {
      throw new IntentValidationException(c.Payload.Field("personId"), "Name a group with personId or with none: true.");
    }

    var command = c.Write.Command("""
        SELECT p.face_id, f.minnex_item_id, f.kind FROM face_people AS p
        JOIN faces AS f ON f.id = p.face_id AND f.state = 'current'
        LEFT JOIN face_answers AS a ON a.face_id = p.face_id
        WHERE p.group_face_id = $group AND p.owner_person_id IS NULL
          AND (a.answer IS NULL OR a.answer = 'none')
        ORDER BY f.ordinal;
        """);
    command.Parameters.AddWithValue("$group", c.Targets[0]);
    var members = new List<FaceTarget>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        members.Add(new FaceTarget(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
      }
    }

    if (members.Count == 0)
    {
      throw new IntentValidationException(IntentCommandContext.TargetField(0), $"No unknown group '{c.Targets[0]}' has faces to name.");
    }

    if (!none)
    {
      personId = FittingPerson(c, c.Payload.RequiredString("personId"), c.Payload.Field("personId"), members);
    }

    var faces = c.Payload.OptionalBoolean("twins") == false ? members : WithTwins(c, members);
    foreach (var face in faces)
    {
      if (personId is null)
      {
        SetAnswer(c, face, new JsonObject { ["answer"] = "none" });
      }
      else
      {
        Name(c, face, personId);
      }
    }

    c.Label = personId is null ? $"{FaceCount(faces.Count)} named nobody" : $"{FaceCount(faces.Count)} named {PersonName(c, personId)}";
    c.Write.Queue(IntentWriteKind.FaceIntent);
  }

  /// <summary>
  /// <c>faces.draw</c> {box, personId}: a face the detector missed, drawn on the picture the minnex
  /// item shows ([centre x, centre y, width, height] as fractions, before the user's turn), and who
  /// it is. A drawn face has a box and a person and nothing else.
  /// </summary>
  public static void Draw(IntentCommandContext c)
  {
    c.Payload.AllowOnly("box", "personId");
    var item = c.SingleMinnexItemTarget();
    var box = Box(c);
    // A drawn face is a face of a person.
    var personId = FittingPerson(c, c.Payload.RequiredString("personId"), c.Payload.Field("personId"), [new FaceTarget(string.Empty, item.Id)]);
    var shown = c.Write.Command("SELECT m.shown_revision_id, r.file_copy_id FROM minnex_items AS m LEFT JOIN file_copy_revisions AS r ON r.id = m.shown_revision_id WHERE m.id = $id;");
    shown.Parameters.AddWithValue("$id", item.Id);
    string? revisionId = null;
    string? fileCopyId = item.CanonicalFileCopyId;
    using (var reader = shown.ExecuteReader())
    {
      if (reader.Read())
      {
        revisionId = reader.IsDBNull(0) ? null : reader.GetString(0);
        fileCopyId = reader.IsDBNull(1) ? fileCopyId : reader.GetString(1);
      }
    }

    var faceId = FaceIdentity.NewFaceId();
    var face = new FaceTarget(faceId, item.Id);
    c.Write.Set(IntentKey.Of(IntentTargetKind.Face, faceId, Drawn), FaceIntentStores.DrawnValue(item.Id, revisionId, fileCopyId, box), minnexItemId: item.Id, personId: personId);
    SetAnswer(c, face, new JsonObject { ["answer"] = "person", ["personId"] = personId }, personId);
    c.Write.AddCreated("faceId", faceId);
    c.Label = $"Face drawn for {PersonName(c, personId)}";
    c.Write.Queue(IntentWriteKind.FaceIntent);
  }

  /// <summary><c>setPersonHidden</c> {hidden}: every minnex item with the person is veiled, except on the person's own page.</summary>
  public static void SetPersonHidden(IntentCommandContext c)
  {
    c.Payload.AllowOnly("hidden");
    c.RequireTargetCount(1, "a person");
    var personId = c.PersonTarget();
    var hidden = c.Payload.OptionalBoolean("hidden") ?? throw new IntentValidationException(c.Payload.Field("hidden"), "hidden is true or false.");
    c.Write.Set(IntentKey.Of(IntentTargetKind.Person, personId, "hidden"), hidden ? JsonValue.Create(true) : null, personId: personId);
    c.Label = $"{PersonName(c, personId)}’s photos {(hidden ? "hidden" : "shown again")}";
    c.Write.Queue(IntentWriteKind.PersonHidden);
    if (IntentPetCommands.IsPet(c.Write, personId))
    {
      c.Write.Queue(IntentWriteKind.Pets);
    }
  }

  /// <summary>
  /// Moves the face answers and rejections that name a person who is merged into another person to
  /// that person, in the merge's change set. A rejection of the surviving person on a face that is
  /// now the surviving person is dropped.
  /// </summary>
  public static void MoveFaceIntent(IntentCommandContext c, string merged, string survivor)
  {
    var answers = c.Write.Command("SELECT a.face_id, f.minnex_item_id FROM face_answers AS a LEFT JOIN faces AS f ON f.id = a.face_id WHERE a.person_id = $person ORDER BY a.face_id;");
    answers.Parameters.AddWithValue("$person", merged);
    var named = new List<FaceTarget>();
    using (var reader = answers.ExecuteReader())
    {
      while (reader.Read())
      {
        named.Add(new FaceTarget(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
      }
    }

    foreach (var face in named)
    {
      var key = IntentKey.Of(IntentTargetKind.Face, face.Id, Answer);
      var value = (JsonObject)c.Write.ReadNode(key)!;
      value["personId"] = survivor;
      c.Write.Set(key, value, minnexItemId: face.MinnexItemId, personId: survivor);
    }

    var rejections = c.Write.Command("SELECT r.face_id, f.minnex_item_id FROM face_person_rejections AS r LEFT JOIN faces AS f ON f.id = r.face_id WHERE r.person_id = $person ORDER BY r.face_id;");
    rejections.Parameters.AddWithValue("$person", merged);
    var rejected = new List<FaceTarget>();
    using (var reader = rejections.ExecuteReader())
    {
      while (reader.Read())
      {
        rejected.Add(new FaceTarget(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
      }
    }

    foreach (var face in rejected)
    {
      c.Write.Set(IntentKey.Of(IntentTargetKind.Face, face.Id, "rejection:" + merged), null, minnexItemId: face.MinnexItemId, personId: merged);
      var answer = c.Write.ReadNode(IntentKey.Of(IntentTargetKind.Face, face.Id, Answer));
      if (answer?["personId"]?.GetValue<string>() != survivor)
      {
        c.Write.Set(IntentKey.Of(IntentTargetKind.Face, face.Id, "rejection:" + survivor), new JsonObject(), minnexItemId: face.MinnexItemId, personId: survivor);
      }
    }
  }

  /// <summary>
  /// The faces the user named as a person stop being theirs when they become a pet: each is marked as not a face, in the
  /// change set of the switch, so an undo gives them back.
  /// </summary>
  public static void ReleaseFaces(IntentCommandContext c, string personId)
  {
    var answers = c.Write.Command("SELECT a.face_id, f.minnex_item_id FROM face_answers AS a LEFT JOIN faces AS f ON f.id = a.face_id WHERE a.person_id = $person AND a.answer = 'person' ORDER BY a.face_id;");
    answers.Parameters.AddWithValue("$person", personId);
    var named = new List<FaceTarget>();
    using (var reader = answers.ExecuteReader())
    {
      while (reader.Read())
      {
        named.Add(new FaceTarget(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
      }
    }

    foreach (var face in named)
    {
      SetAnswer(c, face, new JsonObject { ["answer"] = "not_a_face" }, personId);
    }
  }

  /// <summary>
  /// Takes a person's faces in a minnex item away from them, as <c>faces.takeAway</c> does: each face the person is now
  /// (by answer, a name in the file, a photo put with a pet or an automatic name) is said not to be them and is
  /// nobody named here. Returns how many faces it took.
  /// </summary>
  public static int TakeAwayIn(IntentCommandContext c, string personId, string minnexItemId)
  {
    var command = c.Write.Command("""
        SELECT f.id, f.minnex_item_id, f.kind FROM faces AS f
        LEFT JOIN face_people AS p ON p.face_id = f.id
        LEFT JOIN face_answers AS a ON a.face_id = f.id
        WHERE (f.minnex_item_id = $item OR f.minnex_item_id IN (SELECT alias_id FROM minnex_item_aliases WHERE minnex_item_id = $item))
          AND (p.owner_person_id = $person OR (a.answer = 'person' AND a.person_id = $person))
        ORDER BY f.ordinal;
        """);
    command.Parameters.AddWithValue("$item", minnexItemId);
    command.Parameters.AddWithValue("$person", personId);
    var faces = new List<FaceTarget>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        faces.Add(new FaceTarget(reader.GetString(0), minnexItemId, reader.GetString(2)));
      }
    }

    foreach (var face in faces)
    {
      c.Write.Set(IntentKey.Of(IntentTargetKind.Face, face.Id, "rejection:" + personId), new JsonObject(), minnexItemId: face.MinnexItemId, personId: personId);
      if (OwnerNow(c, face.Id) == personId)
      {
        SetAnswer(c, face, new JsonObject { ["answer"] = "none" }, personId);
      }
    }

    return faces.Count;
  }

  /// <summary>
  /// The answers that name a pet on animal faces become no answer (<c>none</c>, as <c>faces.takeAway</c> gives): after the
  /// pet became a person, its animal faces are asked about again. In the caller's change set, so one undo brings the
  /// answers back. A change of species keeps the answers: the species of a pet ranks, it never decides its faces.
  /// </summary>
  public static void ForgetAnimalAnswers(IntentCommandContext c, string petId)
  {
    var answers = c.Write.Command("""
        SELECT a.face_id, f.minnex_item_id FROM face_answers AS a JOIN faces AS f ON f.id = a.face_id AND f.kind = 'animal'
        WHERE a.person_id = $person AND a.answer = 'person' ORDER BY a.face_id;
        """);
    answers.Parameters.AddWithValue("$person", petId);
    var named = new List<FaceTarget>();
    using (var reader = answers.ExecuteReader())
    {
      while (reader.Read())
      {
        named.Add(new FaceTarget(reader.GetString(0), reader.GetString(1), FaceSchema.KindAnimal));
      }
    }

    foreach (var face in named)
    {
      SetAnswer(c, face, new JsonObject { ["answer"] = "none" }, petId);
    }
  }

  /// <summary>The line a face change shows in a history.</summary>
  public static string? HistoryLine(IntentSqlContext ctx, IntentKey key, JsonNode? after)
  {
    if (key.TargetKind == IntentTargetKind.FacePair)
    {
      return after is null ? "Two faces may be one person again" : "Two faces are not the same person";
    }

    if (key.TargetKind != IntentTargetKind.Face)
    {
      return null;
    }

    return key.FieldName switch
    {
      Answer => after?["answer"]?.GetValue<string>() switch
      {
        "person" => $"A face named {Name(ctx, after["personId"]?.GetValue<string>())}",
        "none" => "A face is nobody named here",
        "not_a_face" => "Marked not a face",
        "set_aside" => "A face set aside as someone you don’t know",
        _ when after?["askAgain"] is not null => "A face will be asked about again",
        _ => "A face’s answer taken back",
      },
      "rejection" => after is null ? $"A face could be {Name(ctx, key.FieldElement)} again" : $"A face is not {Name(ctx, key.FieldElement)}",
      Drawn => after is null ? "Drawn face removed" : "Face drawn",
      _ => "A face changed",
    };
  }

  /// <summary>A face a command is about, with the minnex item it is in and its kind.</summary>
  private sealed record FaceTarget(string Id, string? MinnexItemId, string Kind = FaceSchema.KindPerson);

  /// <summary>
  /// A person who fits every face: a person (not a pet) for a face of a person, and a pet of any species or of none
  /// for an animal face. A face is never named as someone of another kind; the species of a pet never refuses a name.
  /// </summary>
  private static string FittingPerson(IntentCommandContext c, string id, string field, IReadOnlyList<FaceTarget> faces)
  {
    var person = c.Person(id, field);
    var read = c.Write.Command("SELECT kind FROM persons WHERE id = $id;");
    read.Parameters.AddWithValue("$id", person);
    string? kind = null;
    using (var reader = read.ExecuteReader())
    {
      if (reader.Read())
      {
        kind = reader.IsDBNull(0) ? null : reader.GetString(0);
      }
    }

    var pet = kind == "pet";
    foreach (var face in faces)
    {
      if (face.Kind == FaceSchema.KindAnimal)
      {
        if (!pet)
        {
          throw new IntentValidationException(field, "The face of an animal is named only as a pet.");
        }
      }
      else if (pet)
      {
        throw new IntentValidationException(field, "A pet is named only on the face of an animal.");
      }
    }

    return person;
  }

  /// <summary>
  /// The faces of these ids, each once, in the order given, in one read however many there are. An unknown id is a
  /// VALIDATION_ERROR naming the field <paramref name="fieldOf"/> gives for its place in the list.
  /// </summary>
  private static List<FaceTarget> FacesById(IntentCommandContext c, IReadOnlyList<string> ids, Func<int, string> fieldOf)
  {
    var command = c.Write.Command("""
        SELECT k.key, f.id, COALESCE((SELECT a.minnex_item_id FROM minnex_item_aliases AS a WHERE a.alias_id = f.minnex_item_id), f.minnex_item_id), f.kind
        FROM json_each($ids) AS k LEFT JOIN faces AS f ON f.id = k.value
        ORDER BY k.key;
        """);
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
    var faces = new List<FaceTarget>(ids.Count);
    var seen = new HashSet<string>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      if (reader.IsDBNull(1))
      {
        var at = reader.GetInt32(0);
        throw new IntentValidationException(fieldOf(at), $"No face '{ids[at]}' exists.");
      }

      if (seen.Add(reader.GetString(1)))
      {
        faces.Add(new FaceTarget(reader.GetString(1), reader.GetString(2), reader.GetString(3)));
      }
    }

    return faces;
  }

  /// <summary>
  /// The faces the targets name, each once, with their twins unless the payload says
  /// <c>twins: false</c>. A face that is not known is a VALIDATION_ERROR naming its target.
  /// </summary>
  private static List<FaceTarget> FaceTargets(IntentCommandContext c, bool twins = true)
  {
    c.RequireTargets("one or more faces");
    var faces = FacesById(c, c.Targets, IntentCommandContext.TargetField);
    return twins && c.Payload.OptionalBoolean("twins") != false ? WithTwins(c, faces) : faces;
  }

  /// <summary>
  /// The faces and every face in their twin sets, each once, in the order given with twins after their face. One read
  /// finds every twin, through the faces' twin sets, so hundreds of faces cost no more than a few.
  /// </summary>
  private static List<FaceTarget> WithTwins(IntentCommandContext c, List<FaceTarget> faces)
  {
    var command = c.Write.Command("""
        SELECT p.face_id, t.face_id, f.minnex_item_id, f.kind FROM json_each($ids) AS k
        JOIN face_people AS p ON p.face_id = k.value AND p.twin_face_id IS NOT NULL
        JOIN face_people AS t ON t.twin_face_id = p.twin_face_id
        JOIN faces AS f ON f.id = t.face_id AND f.state = 'current'
        ORDER BY f.ordinal;
        """);
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(faces.Select(face => face.Id)));
    var twinsOf = new Dictionary<string, List<FaceTarget>>(StringComparer.Ordinal);
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        if (!twinsOf.TryGetValue(reader.GetString(0), out var twins))
        {
          twins = [];
          twinsOf[reader.GetString(0)] = twins;
        }

        twins.Add(new FaceTarget(reader.GetString(1), reader.GetString(2), reader.GetString(3)));
      }
    }

    var result = new List<FaceTarget>(faces.Count);
    var seen = new HashSet<string>(StringComparer.Ordinal);
    foreach (var face in faces)
    {
      if (seen.Add(face.Id))
      {
        result.Add(face);
      }

      foreach (var twin in twinsOf.GetValueOrDefault(face.Id) ?? [])
      {
        if (seen.Add(twin.Id))
        {
          result.Add(twin);
        }
      }
    }

    return result;
  }

  /// <summary>The face is the person: its answer, and no rejection of that person.</summary>
  private static void Name(IntentCommandContext c, FaceTarget face, string personId)
  {
    SetAnswer(c, face, new JsonObject { ["answer"] = "person", ["personId"] = personId }, personId);
    var rejection = IntentKey.Of(IntentTargetKind.Face, face.Id, "rejection:" + personId);
    if (c.Write.Read(rejection) is not null)
    {
      c.Write.Set(rejection, null, minnexItemId: face.MinnexItemId, personId: personId);
    }
  }

  private static void SetAnswer(IntentCommandContext c, FaceTarget face, JsonObject value, string? personId = null) =>
      c.Write.Set(IntentKey.Of(IntentTargetKind.Face, face.Id, Answer), value, minnexItemId: face.MinnexItemId, personId: personId);

  /// <summary>The person a face is now: its answer, else the name its file gives it or an automatic name.</summary>
  private static string? OwnerNow(IntentCommandContext c, string faceId)
  {
    var answer = c.Write.ReadNode(IntentKey.Of(IntentTargetKind.Face, faceId, Answer));
    if (answer?["answer"] is { } kind)
    {
      return kind.GetValue<string>() == "person" ? answer["personId"]?.GetValue<string>() : null;
    }

    var command = c.Write.Command("SELECT owner_person_id FROM face_people WHERE face_id = $id;");
    command.Parameters.AddWithValue("$id", faceId);
    return command.ExecuteScalar() as string;
  }

  /// <summary>The box of <c>faces.draw</c>: four fractions, a positive width and height, the centre on the picture.</summary>
  private static FaceBox Box(IntentCommandContext c)
  {
    var field = c.Payload.Field("box");
    if (c.Payload.OptionalElement("box") is not { ValueKind: JsonValueKind.Array } element || element.GetArrayLength() != 4)
    {
      throw new IntentValidationException(field, "box is [centre x, centre y, width, height] as fractions of the picture.");
    }

    var values = new double[4];
    var index = 0;
    foreach (var value in element.EnumerateArray())
    {
      if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out values[index]) || !double.IsFinite(values[index]))
      {
        throw new IntentValidationException(field, "box holds four numbers.");
      }

      index++;
    }

    if (values[0] is < 0 or > 1 || values[1] is < 0 or > 1 || values[2] is <= 0 or > 1 || values[3] is <= 0 or > 1)
    {
      throw new IntentValidationException(field, "A box's centre lies on the picture and its width and height are above 0 and at most 1.");
    }

    return new FaceBox(values[0], values[1], values[2], values[3]);
  }

  private static string PersonName(IntentCommandContext c, string personId) => IntentPeopleCommands.PersonName(c.Write, personId) ?? "Someone";

  private static string Name(IntentSqlContext ctx, string? personId) =>
      personId is null ? "someone" : IntentPeopleCommands.PersonName(ctx, personId) ?? "someone";

  private static string FaceCount(int count) =>
      count == 1 ? "1 face" : string.Create(CultureInfo.InvariantCulture, $"{count:N0} faces");
}
