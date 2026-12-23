using System.Globalization;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Pets: persons with a kind and a species, in the person registry beside the people. A pet, of any species or of none,
/// owns animal faces in the people engine, named as a person's faces are named (<c>faces.assign</c>); the
/// photos the user put with it (<c>pet_photos</c>) have it in them, as a person tagged in a file is. Every change
/// records the pet, so its history shows it.
/// </summary>
internal static class IntentPetCommands
{
  /// <summary>Whether the person is a pet.</summary>
  public static bool IsPet(IntentSqlContext ctx, string personId)
  {
    var command = ctx.Command("SELECT kind FROM persons WHERE id = $id;");
    command.Parameters.AddWithValue("$id", personId);
    return command.ExecuteScalar() is "pet";
  }

  /// <summary>
  /// Whether the user put a photo with the pet. Only a pet has photos this way: the rows a pet that became a person
  /// again keeps (for when it is a pet again) neither veil a photo nor keep the person from being removed.
  /// </summary>
  public static bool HasPhotos(IntentSqlContext ctx, string petId)
  {
    var command = ctx.Command("SELECT EXISTS (SELECT 1 FROM pet_photos AS p JOIN persons AS pet ON pet.id = p.pet_id AND pet.kind = 'pet' WHERE p.pet_id = $id);");
    command.Parameters.AddWithValue("$id", petId);
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
  }


  /// <summary>The person a setting or a command names as the user: never a pet.</summary>
  public static string NotAPet(IntentCommandContext c, string personId, string field) =>
      IsPet(c.Write, personId) ? throw new IntentValidationException(field, "A pet cannot be you.") : personId;

  /// <summary><c>pets.create</c> {name, species?}: a pet with a name and the species it is.</summary>
  public static void Create(IntentCommandContext c)
  {
    c.Payload.AllowOnly("name", "species");
    c.RequireTargetCount(0, string.Empty);
    var name = c.Payload.RequiredString("name", IntentPeopleCommands.MaxNameLength);
    if (name.Length == 0)
    {
      throw new IntentValidationException(c.Payload.Field("name"), "name must not be empty.");
    }

    var personId = c.Write.NewId("person");
    SetPerson(c, personId, "state", "active");
    SetPerson(c, personId, "name", name);
    SetPerson(c, personId, "kind", "pet");
    SetPerson(c, personId, "species", Species(c));
    c.Write.AddCreated("personId", personId);
    c.Label = $"{name} added";
    c.Write.Queue(IntentWriteKind.Pets);
  }

  /// <summary>
  /// <c>people.makePet</c> {species?}: the person is a pet. The photos they are in stay with the pet; the faces the
  /// user named as them are not people's faces, so they are marked as not a face; the links to people and the portrait
  /// go (the portrait photo becomes the cover). Undo makes them a person again with their faces and links. A hidden
  /// person stays hidden: their photos are veiled through the pet's photos from this change on.
  /// </summary>
  /// <remarks>
  /// It is one change set: one change per photo they are in and one per face named as them, so one undo takes it all
  /// back. That is a few rows per photo in one write transaction, as adding as many photos to an album is: a person in
  /// 100,000 photos writes some 200,000 rows, a few seconds of one write turn, and nothing reads the library for it.
  /// </remarks>
  public static void MakePet(IntentCommandContext c)
  {
    c.Payload.AllowOnly("species");
    c.RequireTargetCount(1, "a person");
    var personId = c.PersonTarget();
    if (IsPet(c.Write, personId))
    {
      throw new IntentValidationException(IntentCommandContext.TargetField(0), "This is a pet already.");
    }

    if (c.Write.ReadNode(IntentKey.Of(IntentTargetKind.LibrarySetting, IntentSettings.Me, "value"))?.GetValue<string>() == personId)
    {
      throw new IntentValidationException(IntentCommandContext.TargetField(0), "The person who is you cannot be a pet.");
    }

    var name = IntentPeopleCommands.PersonName(c.Write, personId) ?? "Someone";
    SetPerson(c, personId, "kind", "pet");
    SetPerson(c, personId, "species", Species(c));
    var photos = new HashSet<string>(StringComparer.Ordinal);
    var inPhotos = c.Write.Command("SELECT ip.minnex_item_id FROM item_people AS ip JOIN minnex_items AS m ON m.id = ip.minnex_item_id AND m.state = 'active' WHERE ip.person_id = $id ORDER BY ip.minnex_item_id;");
    inPhotos.Parameters.AddWithValue("$id", personId);
    using (var reader = inPhotos.ExecuteReader())
    {
      while (reader.Read())
      {
        photos.Add(reader.GetString(0));
      }
    }

    foreach (var minnexItemId in photos)
    {
      c.Write.Set(PhotoKey(personId, minnexItemId), new JsonObject(), minnexItemId: minnexItemId, personId: personId);
    }

    var portrait = c.EntityField(IntentTargetKind.Person, personId, "portrait")?.GetValue<string>();
    if (portrait is not null)
    {
      var shown = c.Write.Command("""
          SELECT COALESCE((SELECT a.minnex_item_id FROM minnex_item_aliases AS a WHERE a.alias_id = f.minnex_item_id), f.minnex_item_id)
          FROM faces AS f WHERE f.id = $face;
          """);
      shown.Parameters.AddWithValue("$face", portrait);
      if (shown.ExecuteScalar() is string coverItem && photos.Contains(coverItem))
      {
        SetPerson(c, personId, "cover", coverItem);
      }

      SetPerson(c, personId, "portrait", null);
    }

    IntentFaceCommands.ReleaseFaces(c, personId);
    IntentPeopleCommands.DropLinks(c, personId);
    c.Label = $"{name} is a pet";
    c.Write.Queue(IntentWriteKind.PeopleRecords);
    c.Write.Queue(IntentWriteKind.FaceIntent);
    c.Write.Queue(IntentWriteKind.Pets);
  }

  /// <summary>
  /// <c>pets.makePerson</c>: the pet is a person. The links to people go; the photos put with the pet stay recorded,
  /// and are the pet's again if it becomes a pet again, as people's photos are found by their faces. The answers that
  /// name it on animal faces become no answer, so those faces are asked about again; one undo brings them back.
  /// </summary>
  public static void MakePerson(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    var petId = PetTarget(c);
    IntentFaceCommands.ForgetAnimalAnswers(c, petId);
    SetPerson(c, petId, "kind", null);
    SetPerson(c, petId, "species", null);
    SetPerson(c, petId, "cover", null);
    IntentPeopleCommands.DropLinks(c, petId);
    c.Label = $"{IntentPeopleCommands.PersonName(c.Write, petId) ?? "Someone"} is a person";
    c.Write.Queue(IntentWriteKind.PeopleRecords);
    c.Write.Queue(IntentWriteKind.FaceIntent);
    c.Write.Queue(IntentWriteKind.Pets);
  }

  /// <summary>
  /// <c>pets.addPhotos</c> {petId}: the minnex items are photos of the pet. The pet is in them, and in a photo with one
  /// animal of its species, where no other pet of the species is put, that animal's face is the pet's.
  /// </summary>
  public static void AddPhotos(IntentCommandContext c)
  {
    c.Payload.AllowOnly("petId");
    var petId = Pet(c, c.Payload.RequiredString("petId"), c.Payload.Field("petId"));
    var added = 0;
    foreach (var item in c.MinnexItemTargets())
    {
      if (c.Write.Set(PhotoKey(petId, item.Id), new JsonObject(), minnexItemId: item.Id, personId: petId) is not null)
      {
        added++;
      }
    }

    c.Label = $"{IntentCommandContext.Count(added, "photo", "photos")} added to {IntentPeopleCommands.PersonName(c.Write, petId) ?? "a pet"}";
    c.Write.Queue(IntentWriteKind.Pets);
  }

  /// <summary>
  /// <c>pets.removePhotos</c> {petId}: the minnex items are not photos of the pet. A photo the user put with the pet
  /// leaves it, and the pet's faces in each photo are taken away from it (<c>faces.takeAway</c>), so the engine does not
  /// name them as the pet again. One undo puts both back.
  /// </summary>
  public static void RemovePhotos(IntentCommandContext c)
  {
    c.Payload.AllowOnly("petId");
    var petId = Pet(c, c.Payload.RequiredString("petId"), c.Payload.Field("petId"));
    var removed = 0;
    var faces = 0;
    foreach (var item in c.MinnexItemTargets())
    {
      var put = c.Write.Set(PhotoKey(petId, item.Id), null, minnexItemId: item.Id, personId: petId) is not null;
      var taken = IntentFaceCommands.TakeAwayIn(c, petId, item.Id);
      faces += taken;
      if (put || taken > 0)
      {
        removed++;
      }
    }

    c.Label = $"{IntentCommandContext.Count(removed, "photo", "photos")} taken out of {IntentPeopleCommands.PersonName(c.Write, petId) ?? "a pet"}";
    c.Write.Queue(IntentWriteKind.Pets);
    if (faces > 0)
    {
      c.Write.Queue(IntentWriteKind.FaceIntent);
    }
  }

  /// <summary>A link between a pet and a person is the person's being the pet's owner; no other link has a pet in it.</summary>
  public static void CheckLink(IntentCommandContext c, string a, string b, string kind)
  {
    var aPet = IsPet(c.Write, a);
    var bPet = IsPet(c.Write, b);
    if (!aPet && !bPet)
    {
      if (kind is "owner" or "pet")
      {
        throw new IntentValidationException(c.Payload.Field("kind"), "Owner and pet link a person and a pet.");
      }

      return;
    }

    if (aPet && bPet)
    {
      throw new IntentValidationException(IntentCommandContext.TargetField(1), "A pet is linked to a person, not to another pet.");
    }

    if (kind != (bPet ? "owner" : "pet"))
    {
      throw new IntentValidationException(c.Payload.Field("kind"), "A person is the owner of a pet, and a pet is the pet of a person.");
    }
  }

  /// <summary>The person a target names, who must be a pet.</summary>
  public static string PetTarget(IntentCommandContext c, int index = 0)
  {
    c.RequireTargetCount(1, "a pet");
    return Pet(c, c.Targets[index], IntentCommandContext.TargetField(index));
  }

  public static string Pet(IntentCommandContext c, string id, string field)
  {
    var personId = c.Person(id, field);
    return IsPet(c.Write, personId) ? personId : throw new IntentValidationException(field, "This is not a pet.");
  }

  public static IntentKey PhotoKey(string petId, string minnexItemId) => new(IntentTargetKind.Person, petId, minnexItemId, "photo");


  /// <summary>The species the payload names: the short list's key, or the word typed; none when it has none.</summary>
  public static string? Species(IntentCommandContext c) =>
      PetSpecies.Normalise(c.Payload.OptionalString("species", PetSpecies.MaxLength));

  private static void SetPerson(IntentCommandContext c, string personId, string field, JsonNode? value) =>
      c.Write.Set(IntentKey.Of(IntentTargetKind.Person, personId, field), value, personId: personId);
}
