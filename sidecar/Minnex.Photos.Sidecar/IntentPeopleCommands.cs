using System.Globalization;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar.People;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The person registry (engine contract 4.3.10 and 4.3.12): persons, their other names, circles
/// and dates, relationship links and rejected family suggestions. Every change about a person
/// records the person, so the person page's history shows it.
/// </summary>
internal static class IntentPeopleCommands
{
  public const int MaxNameLength = 200;

  /// <summary>The earliest year of a birth or death value.</summary>
  public const int FirstLifeYear = 1800;

  /// <summary>"a is b's kind" read from b's side: b is a's inverse kind.</summary>
  public static readonly IReadOnlyDictionary<string, string> InverseKinds = new Dictionary<string, string>(StringComparer.Ordinal)
  {
    ["partner"] = "partner",
    ["parent"] = "child",
    ["child"] = "parent",
    ["sibling"] = "sibling",
    ["grandparent"] = "grandchild",
    ["grandchild"] = "grandparent",
    ["auncle"] = "nibling",
    ["nibling"] = "auncle",
    ["cousin"] = "cousin",
    ["parentinlaw"] = "childinlaw",
    ["childinlaw"] = "parentinlaw",
    ["siblinginlaw"] = "siblinginlaw",
    ["inlaw"] = "inlaw",
    ["friend"] = "friend",
    ["colleague"] = "colleague",
    ["neighbour"] = "neighbour",
    ["classmate"] = "classmate",
    ["owner"] = "pet",
    ["pet"] = "owner",
  };

  /// <summary>The circle a relationship to the user puts the other person in.</summary>
  private static readonly IReadOnlyDictionary<string, string> CircleOfKind = new Dictionary<string, string>(StringComparer.Ordinal)
  {
    ["partner"] = "Family",
    ["parent"] = "Family",
    ["child"] = "Family",
    ["sibling"] = "Family",
    ["grandparent"] = "Family",
    ["grandchild"] = "Family",
    ["auncle"] = "Family",
    ["nibling"] = "Family",
    ["cousin"] = "Family",
    ["parentinlaw"] = "Family",
    ["childinlaw"] = "Family",
    ["siblinginlaw"] = "Family",
    ["inlaw"] = "Family",
    ["friend"] = "Friends",
    ["colleague"] = "Work",
  };

  private static readonly string[] LinkHows = { "typed", "family_suggestion", "relationship_to_me", "circle_offer" };
  private static readonly string[] DateKinds = { "anniversary", "memorial", "met", "other" };

  public static void Create(IntentCommandContext c)
  {
    c.Payload.AllowOnly("name", "contactRef");
    c.RequireTargetCount(0, string.Empty);
    var name = RequiredName(c.Payload);
    var personId = c.Write.NewId("person");
    SetPerson(c, personId, "state", "active");
    SetPerson(c, personId, "name", name);
    if (ContactRef.FromPayload(c.Payload, "contactRef") is { } contactRef)
    {
      LinkContact(c, personId, contactRef);
    }

    c.Write.AddCreated("personId", personId);
    c.Label = $"{name} added";
    c.Write.Queue(IntentWriteKind.PeopleRecords);
  }

  public static void Update(IntentCommandContext c)
  {
    c.Payload.AllowOnly("name", "alsoCalled", "born", "died", "sex", "circles", "favourite", "coverFaceId", "contactRef", "removeContactRef", "species", "coverMinnexItemId");
    c.RequireTargetCount(1, "a person");
    var personId = c.PersonTarget();
    if (c.Payload.Has("name"))
    {
      SetPerson(c, personId, "name", c.Payload.OptionalString("name", MaxNameLength) is { Length: > 0 } name ? name : null);
    }

    var born = c.Payload.Has("born") ? LifeDate(c, "born") : c.EntityField(IntentTargetKind.Person, personId, "born")?.GetValue<string>();
    var died = c.Payload.Has("died") ? LifeDate(c, "died") : c.EntityField(IntentTargetKind.Person, personId, "died")?.GetValue<string>();
    if (born is not null && died is not null && LatestDay(died) < EarliestDay(born))
    {
      throw new IntentValidationException(c.Payload.Field(c.Payload.Has("died") ? "died" : "born"), "A person cannot die before they are born.");
    }

    if (c.Payload.Has("born"))
    {
      SetPerson(c, personId, "born", born);
    }

    if (c.Payload.Has("died"))
    {
      SetPerson(c, personId, "died", died);
    }

    if (c.Payload.Has("sex"))
    {
      SetPerson(c, personId, "sex", c.Payload.OptionalChoice("sex", new[] { "f", "m" }));
    }

    if (c.Payload.Has("species"))
    {
      RequirePet(c, personId, "species");
      var species = IntentPetCommands.Species(c);
      if (c.Write.Set(IntentKey.Of(IntentTargetKind.Person, personId, "species"), species, personId: personId) is not null)
      {
        c.Write.Queue(IntentWriteKind.FaceIntent);
      }
    }

    if (c.Payload.Has("coverMinnexItemId"))
    {
      RequirePet(c, personId, "coverMinnexItemId");
      SetCover(c, personId);
    }

    if (c.Payload.OptionalBoolean("favourite") is { } favourite)
    {
      SetPerson(c, personId, "favourite", favourite ? true : null);
    }

    if (c.Payload.Has("coverFaceId"))
    {
      SetPortrait(c, personId);
    }

    if (ContactRef.FromPayload(c.Payload, "contactRef") is { } contactRef)
    {
      LinkContact(c, personId, contactRef);
    }

    if (ContactRef.FromPayload(c.Payload, "removeContactRef") is { } removed)
    {
      UnlinkContact(c, personId, removed);
    }

    if (c.Payload.OptionalStrings("alsoCalled", maxCount: 100, maxLength: MaxNameLength) is { } aliases)
    {
      SetList(c, personId, "alias", "alias", aliases);
    }

    if (c.Payload.OptionalStrings("circles", maxCount: 100, maxLength: MaxNameLength) is { } circles)
    {
      SetList(c, personId, "circle", "circle", circles);
    }

    c.Label = $"{PersonName(c.Write, personId) ?? "Someone"} changed";
    c.Write.Queue(c.Payload.Has("born") || c.Payload.Has("died") ? IntentWriteKind.LifeDates : IntentWriteKind.PeopleRecords);
    if (IntentPetCommands.IsPet(c.Write, personId))
    {
      // The Pets filter names a pet and files it under its species: its photos' values follow a new name or species.
      c.Write.Queue(IntentWriteKind.Pets);
    }
  }

  public static void SetMe(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    c.RequireTargetCount(1, "the person who is you");
    var personId = IntentPetCommands.NotAPet(c, c.PersonTarget(), IntentCommandContext.TargetField(0));
    c.Write.Set(IntentKey.Of(IntentTargetKind.LibrarySetting, IntentSettings.Me, "value"), JsonValue.Create(personId), personId: personId);
    c.Action = "setting.set";
    c.Label = $"{PersonName(c.Write, personId) ?? "Someone"} is you";
    c.Write.Queue(IntentWriteKind.MeSetting);
  }

  public static void ClearMe(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    c.RequireTargetCount(0, string.Empty);
    var key = IntentKey.Of(IntentTargetKind.LibrarySetting, IntentSettings.Me, "value");
    var current = c.Write.ReadNode(key)?.GetValue<string>();
    c.Write.Set(key, null, personId: current);
    c.Action = "setting.set";
    c.Label = "Cleared who is you";
    c.Write.Queue(IntentWriteKind.MeSetting);
  }

  public static void Remove(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    c.RequireTargetCount(1, "a person");
    var personId = c.PersonTarget();
    var createdBy = c.Write.Command("SELECT created_by FROM persons WHERE id = $id;");
    createdBy.Parameters.AddWithValue("$id", personId);
    if (createdBy.ExecuteScalar() is "embedded_name")
    {
      throw new IntentValidationException(IntentCommandContext.TargetField(0), "A person named in the files cannot be removed.");
    }

    if (c.Services.Evidence?.PersonHasPhotos(c.Write, personId) == true || IntentPetCommands.HasPhotos(c.Write, personId))
    {
      throw new IntentValidationException(IntentCommandContext.TargetField(0), "A person who is in photos cannot be removed.");
    }

    SetPerson(c, personId, "state", "removed");
    c.Label = "Person removed";
    c.Write.Queue(IntentWriteKind.PeopleRecords);
  }

  /// <summary>
  /// Two records of one person become one. Every row about the merged person moves to the
  /// surviving one in this change set: links (a link between the two, and one the survivor
  /// already has with the same person, go), rejected suggestions, dates, homes, home memberships
  /// and rejections, stints, circles, other names, links to records of other apps and "me". The survivor keeps its own single
  /// fields and takes the merged person's birth, death, gender words and portrait where it has
  /// none. <c>name</c> is the name the survivor keeps; the name it does not keep, and the merged
  /// person's, become other names of the survivor, so either is still found. Undo restores both
  /// persons and every row.
  /// </summary>
  public static void Merge(IntentCommandContext c)
  {
    c.Payload.AllowOnly("intoPersonId", "name");
    c.RequireTargetCount(1, "the person to merge");
    var merged = c.Person(c.Targets[0], IntentCommandContext.TargetField(0), allowRemoved: true);
    var survivor = c.Person(c.Payload.RequiredString("intoPersonId"), c.Payload.Field("intoPersonId"));
    if (merged == survivor)
    {
      throw new IntentValidationException(c.Payload.Field("intoPersonId"), "A person cannot be merged into themselves.");
    }

    if (IntentPetCommands.IsPet(c.Write, merged) || IntentPetCommands.IsPet(c.Write, survivor))
    {
      throw new IntentValidationException(c.Payload.Field("intoPersonId"), "A pet cannot be merged with another.");
    }

    var chosenName = c.Payload.OptionalString("name", MaxNameLength) is { } typed && typed.Trim().Length > 0 ? typed.Trim() : null;
    var mergedName = PersonName(c.Write, merged);
    var survivorName = PersonName(c.Write, survivor);
    SetPerson(c, merged, "merged_into", survivor);
    MoveLinks(c, merged, survivor);
    MoveLinkRejections(c, merged, survivor);
    MoveDates(c, merged, survivor);
    MoveHomes(c, merged, survivor);
    MoveStints(c, merged, survivor);
    IntentFaceCommands.MoveFaceIntent(c, merged, survivor);
    foreach (var list in new[] { "alias", "circle", "contact" })
    {
      foreach (var key in ListKeys(c, merged, list))
      {
        var value = c.Write.ReadNode(key);
        c.Write.Set(key, null, personId: merged);
        c.Write.Set(key with { TargetId = survivor }, value, personId: survivor);
      }
    }

    var me = IntentKey.Of(IntentTargetKind.LibrarySetting, IntentSettings.Me, "value");
    if (c.Write.ReadNode(me)?.GetValue<string>() == merged)
    {
      c.Write.Set(me, JsonValue.Create(survivor), personId: survivor);
    }

    MoveSameRejections(c, merged, survivor);
    KeepNames(c, survivor, chosenName, survivorName, mergedName);
    FillBlanks(c, merged, survivor);
    c.Write.Touch(null, survivor);
    c.Label = $"Merged into {PersonName(c.Write, survivor) ?? "Someone"}";
    c.Write.Queue(IntentWriteKind.PersonMerge);
  }

  /// <summary>
  /// <c>people.rejectSame</c>: the two persons are not the same person; they are not offered as one again. Undo
  /// offers them again.
  /// </summary>
  public static void RejectSame(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    c.RequireTargetCount(2, "the two persons that are not the same person");
    var a = c.Person(c.Targets[0], IntentCommandContext.TargetField(0));
    var b = c.Person(c.Targets[1], IntentCommandContext.TargetField(1));
    if (a == b)
    {
      throw new IntentValidationException(IntentCommandContext.TargetField(1), "The two are one person already.");
    }

    c.Write.Set(IntentKey.Pair(IntentTargetKind.PersonPair, a, b, "not_same"), new JsonObject(), personId: a);
    c.Label = "Same-person suggestion not offered again";
  }

  public static void AddLink(IntentCommandContext c)
  {
    c.Payload.AllowOnly("kind", "how", "reason");
    var (a, b) = PersonPair(c);
    var kind = c.Payload.RequiredChoice("kind", IntentSchema.LinkKinds);
    IntentPetCommands.CheckLink(c, a, b, kind);
    var how = c.Payload.OptionalChoice("how", LinkHows) ?? "typed";
    var value = new JsonObject { ["a"] = a, ["b"] = b, ["kind"] = kind, ["how"] = how };
    if (c.Payload.OptionalElement("reason") is { } reason)
    {
      value["reason"] = JsonNode.Parse(reason.GetRawText());
      // A suggestion follows from links: each it names must be there, so the link goes when one of them goes.
      foreach (var (low, high) in FamilyLinkChecks.Because(value["reason"]!.ToJsonString()))
      {
        if (c.Write.Read(IntentKey.Pair(IntentTargetKind.PersonPair, low, high, "link")) is null)
        {
          throw new IntentValidationException(c.Payload.Field("reason"), "A link this suggestion follows from is no longer there.");
        }
      }
    }

    var before = FamilyLinkChecks.Keys(c.Write);
    var key = IntentKey.Pair(IntentTargetKind.PersonPair, a, b, "link");
    // A link of another kind for the pair goes, and with it the links accepted because of it.
    if (c.Write.ReadNode(key) is { } old && !SameLink(old, a, kind))
    {
      DropFollowers(c, a, b);
    }

    // One link per pair: a new link replaces the old one, which is the change's value before.
    c.Write.Set(key, value, personId: a);
    FamilyLinkChecks.RequireNoNewConflict(c, before, links => $"It does not fit the family: {FamilyLinkChecks.List(links)}.");
    // A relationship to the user puts the other person in its circle.
    var me = c.Write.ReadNode(IntentKey.Of(IntentTargetKind.LibrarySetting, IntentSettings.Me, "value"))?.GetValue<string>();
    if (CircleOfKind.TryGetValue(kind, out var circle) && (a == me || b == me))
    {
      var other = a == me ? b : a;
      var circleKey = IntentKey.Of(IntentTargetKind.Person, other, "circle:" + ListKey(circle));
      if (c.Write.Read(circleKey) is null)
      {
        c.Write.Set(circleKey, new JsonObject { ["circle"] = circle }, personId: other);
      }
    }

    c.Action = how == "circle_offer" ? "circle.accept_offer" : "link.set";
    c.Label = $"{PersonName(c.Write, a) ?? "Someone"} is {PersonName(c.Write, b) ?? "someone"}’s {KindWord(kind)}";
    c.Write.Queue(IntentWriteKind.Relationships);
  }

  public static void RemoveLink(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    var (a, b) = PersonPair(c);
    var key = IntentKey.Pair(IntentTargetKind.PersonPair, a, b, "link");
    if (c.Write.Read(key) is null)
    {
      throw new IntentValidationException("targets", "The two persons have no relationship.");
    }

    // The links accepted because of this one go with it, in the same change set, so one undo brings them all back.
    var followers = DropFollowers(c, a, b);
    c.Write.Set(key, null, personId: a);
    c.Label = followers == 0 ? "Relationship removed" : $"Relationship removed, with {IntentCommandContext.Count(followers, "link", "links")} that followed from it";
    c.Write.Queue(IntentWriteKind.Relationships);
  }

  /// <summary>Takes out the links accepted from a family suggestion that followed from the pair's link; returns how many.</summary>
  private static int DropFollowers(IntentCommandContext c, string a, string b)
  {
    var followers = FamilyLinkChecks.FollowedFrom(c.Write, a, b);
    foreach (var link in followers)
    {
      c.Write.Set(IntentKey.Pair(IntentTargetKind.PersonPair, link.A, link.B, "link"), null, personId: link.A);
    }

    return followers.Count;
  }

  /// <summary>Whether a stored link value says the same as "a is the other's kind", read from either side.</summary>
  private static bool SameLink(JsonNode stored, string a, string kind) =>
      stored["a"]?.GetValue<string>() == a ? stored["kind"]?.GetValue<string>() == kind : stored["kind"]?.GetValue<string>() == InverseKind(kind);

  private static string InverseKind(string kind) => RelationshipKinds.TryParse(kind, out var parsed) ? RelationshipKinds.KeyOf(RelationshipKinds.Inverse(parsed)) : kind;

  /// <summary>The kinds of offer a found circle makes: a workplace, a relationship to the user, a circle of theirs.</summary>
  public static readonly string[] CircleOfferTypes = { "workplace", "relationship", "circle" };

  /// <summary>
  /// <c>circles.rejectOffer</c>: the user says no to an offer of a found circle for one person ("Karla is not in
  /// Family"); the offer is not made for them again. Undo makes it again.
  /// </summary>
  public static void RejectCircleOffer(IntentCommandContext c)
  {
    c.Payload.AllowOnly("type", "value");
    c.RequireTargetCount(1, "a person");
    var person = c.Person(c.Targets[0], IntentCommandContext.TargetField(0));
    var type = c.Payload.RequiredChoice("type", CircleOfferTypes);
    var value = c.Payload.RequiredString("value", 200);
    c.Write.Set(new IntentKey(IntentTargetKind.Person, person, null, "offer_rejection:" + type + "|" + value), new JsonObject(), personId: person);
    c.Label = "Won’t be suggested again";
    c.Write.Queue(IntentWriteKind.Relationships);
  }

  /// <summary>
  /// <c>people.rejectContactOffer</c>: the user says no to one thing a contact card offers for a person (a birthday,
  /// another name, an address or a workplace); it is not offered for them again. Undo offers it again.
  /// </summary>
  public static void RejectContactOffer(IntentCommandContext c)
  {
    c.Payload.AllowOnly("type", "value");
    c.RequireTargetCount(1, "a person");
    var person = c.Person(c.Targets[0], IntentCommandContext.TargetField(0));
    var type = c.Payload.RequiredChoice("type", ContactCards.OfferTypes);
    var value = c.Payload.RequiredString("value", 200);
    if (type == "birthday" && ContactBirthdays.Parse(value) is null)
    {
      throw new IntentValidationException(c.Payload.Field("value"), "A birthday is YYYY-MM-DD, or --MM-DD without a year.");
    }

    c.Write.Set(new IntentKey(IntentTargetKind.Person, person, null, "offer_rejection:" + ContactCards.OfferKey(type, value)), new JsonObject(), personId: person);
    c.Label = type == "birthday" ? "Birthday not suggested again" : "Won’t be suggested again";
    c.Write.Queue(IntentWriteKind.PeopleRecords);
  }

  public static void RejectLinkSuggestion(IntentCommandContext c)
  {
    c.Payload.AllowOnly("kind");
    var (a, b) = PersonPair(c);
    var kind = c.Payload.RequiredChoice("kind", IntentSchema.LinkKinds);
    // Stored smaller id first: "a is b's kind" is the same suggestion as "b is a's inverse kind".
    var stored = string.CompareOrdinal(a, b) < 0 ? kind : InverseKinds[kind];
    c.Write.Set(IntentKey.Pair(IntentTargetKind.PersonPair, a, b, "link_rejection:" + stored), new JsonObject(), personId: a);
    c.Label = "Won’t be suggested again";
    c.Write.Queue(IntentWriteKind.Relationships);
  }

  public static void AddDate(IntentCommandContext c)
  {
    c.Payload.AllowOnly("date", "kind", "label", "withPersonId");
    c.RequireTargetCount(1, "a person");
    var personId = c.PersonTarget();
    var date = c.Payload.RequiredString("date");
    if (!IntentText.TryParseDate(date, out var day) || day.Year < FirstLifeYear)
    {
      throw new IntentValidationException(c.Payload.Field("date"), $"date must be a full date from {FirstLifeYear.ToString(CultureInfo.InvariantCulture)}, YYYY-MM-DD.");
    }

    var value = new JsonObject
    {
      ["personId"] = personId,
      ["kind"] = c.Payload.RequiredChoice("kind", DateKinds),
      ["date"] = date,
    };
    if (c.Payload.OptionalString("label", MaxNameLength) is { Length: > 0 } label)
    {
      value["label"] = label;
    }

    if (c.Payload.OptionalString("withPersonId") is { } withPersonId)
    {
      var other = c.Person(withPersonId, c.Payload.Field("withPersonId"));
      value["withPersonId"] = other != personId
          ? other
          : throw new IntentValidationException(c.Payload.Field("withPersonId"), "A date with a second person names someone else.");
    }

    var dateId = c.Write.NewId("person_date");
    c.Write.Set(IntentKey.Of(IntentTargetKind.PersonDate, dateId, "date"), value, personId: personId);
    c.Write.AddCreated("dateId", dateId);
    c.Label = "Date added";
    c.Write.Queue(IntentWriteKind.Relationships);
  }

  public static void RemoveDate(IntentCommandContext c)
  {
    c.Payload.AllowOnly("dateId");
    c.RequireTargetCount(1, "a person");
    var personId = c.PersonTarget();
    var dateId = c.Payload.RequiredString("dateId");
    var key = IntentKey.Of(IntentTargetKind.PersonDate, dateId, "date");
    var value = c.Write.ReadNode(key);
    if (value is null || (value["personId"]?.GetValue<string>() != personId && value["withPersonId"]?.GetValue<string>() != personId))
    {
      throw new IntentValidationException(c.Payload.Field("dateId"), "The person has no such date.");
    }

    c.Write.Set(key, null, personId: value["personId"]!.GetValue<string>());
    c.Label = "Date removed";
    c.Write.Queue(IntentWriteKind.Relationships);
  }

  /// <summary>The key of an element of a person's list (other names, circles): trimmed, lower case.</summary>
  public static string ListKey(string text) => text.Trim().ToLowerInvariant();

  /// <summary>A person's name, or null when unnamed.</summary>
  public static string? PersonName(IntentSqlContext ctx, string personId)
  {
    var command = ctx.Command("SELECT name FROM persons WHERE id = $id;");
    command.Parameters.AddWithValue("$id", personId);
    return command.ExecuteScalar() as string;
  }

  public static string KindWord(string kind) => kind switch
  {
    "auncle" => "aunt or uncle",
    "nibling" => "niece or nephew",
    "parentinlaw" => "parent-in-law",
    "childinlaw" => "child-in-law",
    "siblinginlaw" => "sibling-in-law",
    "inlaw" => "in-law",
    _ => kind,
  };

  /// <summary>The links of a person to other persons go, each its own change, so an undo brings them back.</summary>
  public static void DropLinks(IntentCommandContext c, string personId)
  {
    var links = PairKeys(c, "SELECT person_low_id, person_high_id FROM person_links WHERE person_low_id = $id UNION SELECT person_low_id, person_high_id FROM person_links WHERE person_high_id = $id;", personId, "link");
    foreach (var key in links)
    {
      c.Write.Set(key, null, personId: personId);
    }
  }

  private static void RequirePet(IntentCommandContext c, string personId, string field)
  {
    if (!IntentPetCommands.IsPet(c.Write, personId))
    {
      throw new IntentValidationException(c.Payload.Field(field), "Only a pet has a species and a cover.");
    }
  }

  /// <summary>A pet's cover is one of its photos; null lets the library choose.</summary>
  private static void SetCover(IntentCommandContext c, string petId)
  {
    var minnexItemId = c.Payload.OptionalString("coverMinnexItemId");
    if (minnexItemId is not null)
    {
      var item = c.MinnexItem(minnexItemId, c.Payload.Field("coverMinnexItemId"));
      if (c.Write.Read(IntentPetCommands.PhotoKey(petId, item.Id)) is null)
      {
        throw new IntentValidationException(c.Payload.Field("coverMinnexItemId"), "A cover must be one of the pet’s own photos.");
      }

      minnexItemId = item.Id;
    }

    SetPerson(c, petId, "cover", minnexItemId);
  }

  private static void SetPortrait(IntentCommandContext c, string personId)
  {
    var faceId = c.Payload.OptionalString("coverFaceId");
    if (faceId is not null && c.Services.Evidence?.FaceOwner(c.Write, faceId) != personId)
    {
      throw new IntentValidationException(c.Payload.Field("coverFaceId"), "A portrait must be one of the person's own faces.");
    }

    SetPerson(c, personId, "portrait", faceId);
    c.Action = "person.set_portrait";
  }

  /// <summary>Replaces a person's list with the given elements: one change per element added or taken away.</summary>
  private static void SetList(IntentCommandContext c, string personId, string list, string property, IReadOnlyList<string> values)
  {
    var wanted = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var value in values)
    {
      wanted.TryAdd(ListKey(value), value);
    }

    foreach (var key in ListKeys(c, personId, list).Where(key => !wanted.ContainsKey(key.FieldElement)))
    {
      c.Write.Set(key, null, personId: personId);
    }

    foreach (var (key, value) in wanted)
    {
      c.Write.Set(IntentKey.Of(IntentTargetKind.Person, personId, $"{list}:{key}"), new JsonObject { [property] = value }, personId: personId);
    }
  }

  private static List<IntentKey> ListKeys(IntentCommandContext c, string personId, string list)
  {
    var command = c.Write.Command(list switch
    {
      "alias" => "SELECT alias_key FROM person_aliases WHERE person_id = $id ORDER BY alias_key;",
      "contact" => "SELECT contact_key FROM person_contacts WHERE person_id = $id ORDER BY contact_key;",
      _ => "SELECT circle_key FROM person_circles WHERE person_id = $id ORDER BY circle_key;",
    });
    command.Parameters.AddWithValue("$id", personId);
    var keys = new List<IntentKey>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      keys.Add(IntentKey.Of(IntentTargetKind.Person, personId, $"{list}:{reader.GetString(0)}"));
    }

    return keys;
  }

  private static void MoveLinks(IntentCommandContext c, string merged, string survivor)
  {
    var links = PairKeys(c, "SELECT person_low_id, person_high_id FROM person_links WHERE person_low_id = $id UNION SELECT person_low_id, person_high_id FROM person_links WHERE person_high_id = $id;", merged, "link");
    foreach (var key in links)
    {
      var value = (JsonObject)c.Write.ReadNode(key)!;
      var other = key.TargetId == merged ? key.TargetId2! : key.TargetId;
      var storedAt = c.Write.SetterRowId(key);
      c.Write.Set(key, null, personId: merged);
      if (other == survivor)
      {
        continue;
      }

      var target = IntentKey.Pair(IntentTargetKind.PersonPair, survivor, other, "link");
      if (c.Write.Read(target) is not null && c.Write.SetterRowId(target) < storedAt)
      {
        // Both had a link with that person: the one stored first stays.
        continue;
      }

      value["a"] = value["a"]!.GetValue<string>() == merged ? survivor : value["a"]!.GetValue<string>();
      value["b"] = value["b"]!.GetValue<string>() == merged ? survivor : value["b"]!.GetValue<string>();
      c.Write.Set(target, value, personId: survivor);
    }
  }

  private static void MoveLinkRejections(IntentCommandContext c, string merged, string survivor)
  {
    var command = c.Write.Command("""
        SELECT person_a_id, person_b_id, kind FROM person_link_rejections WHERE person_a_id = $id
        UNION SELECT person_a_id, person_b_id, kind FROM person_link_rejections WHERE person_b_id = $id;
        """);
    command.Parameters.AddWithValue("$id", merged);
    var rejections = new List<(string A, string B, string Kind)>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        rejections.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
      }
    }

    foreach (var (a, b, kind) in rejections)
    {
      c.Write.Set(new IntentKey(IntentTargetKind.PersonPair, a, b, "link_rejection:" + kind), null, personId: merged);
      var newA = a == merged ? survivor : a;
      var newB = b == merged ? survivor : b;
      if (newA == newB)
      {
        continue;
      }

      var stored = string.CompareOrdinal(newA, newB) < 0 ? kind : InverseKinds[kind];
      c.Write.Set(IntentKey.Pair(IntentTargetKind.PersonPair, newA, newB, "link_rejection:" + stored), new JsonObject(), personId: survivor);
    }
  }

  /// <summary>
  /// "Not the same person" answers about the merged person hold for the survivor; one between the two goes, as the
  /// user has now said they are one.
  /// </summary>
  private static void MoveSameRejections(IntentCommandContext c, string merged, string survivor)
  {
    var keys = PairKeys(c, "SELECT person_low_id, person_high_id FROM person_same_rejections WHERE person_low_id = $id UNION SELECT person_low_id, person_high_id FROM person_same_rejections WHERE person_high_id = $id;", merged, "not_same");
    foreach (var key in keys)
    {
      var other = key.TargetId == merged ? key.TargetId2! : key.TargetId;
      c.Write.Set(key, null, personId: merged);
      var target = IntentKey.Pair(IntentTargetKind.PersonPair, survivor, other, "not_same");
      if (other != survivor && c.Write.Read(target) is null)
      {
        c.Write.Set(target, new JsonObject(), personId: survivor);
      }
    }
  }

  /// <summary>
  /// The survivor takes the chosen name; the names it does not keep (its own before, and the merged person's) become
  /// its other names.
  /// </summary>
  private static void KeepNames(IntentCommandContext c, string survivor, string? chosenName, string? survivorName, string? mergedName)
  {
    var kept = chosenName ?? survivorName;
    if (chosenName is not null && chosenName != survivorName)
    {
      SetPerson(c, survivor, "name", chosenName);
    }

    foreach (var name in new[] { survivorName, mergedName })
    {
      if (string.IsNullOrWhiteSpace(name) || (kept is not null && ListKey(name) == ListKey(kept)))
      {
        continue;
      }

      var key = IntentKey.Of(IntentTargetKind.Person, survivor, "alias:" + ListKey(name));
      if (c.Write.Read(key) is null)
      {
        c.Write.Set(key, new JsonObject { ["alias"] = name.Trim() }, personId: survivor);
      }
    }

    // The name the survivor keeps is its name, not also one of its other names.
    if (kept is not null)
    {
      var own = IntentKey.Of(IntentTargetKind.Person, survivor, "alias:" + ListKey(kept));
      if (c.Write.Read(own) is not null)
      {
        c.Write.Set(own, null, personId: survivor);
      }
    }
  }

  /// <summary>
  /// The survivor's birth, death, gender words and portrait, where it has none, come from the merged person. A birth
  /// or death that would put the death before the birth is left out.
  /// </summary>
  private static void FillBlanks(IntentCommandContext c, string merged, string survivor)
  {
    string? Field(string personId, string field) => c.EntityField(IntentTargetKind.Person, personId, field)?.GetValue<string>();
    var born = Field(survivor, "born");
    var died = Field(survivor, "died");
    if (born is null && Field(merged, "born") is { } mergedBorn && (died is null || LatestDay(died) >= EarliestDay(mergedBorn)))
    {
      SetPerson(c, survivor, "born", mergedBorn);
      born = mergedBorn;
    }

    if (died is null && Field(merged, "died") is { } mergedDied && (born is null || LatestDay(mergedDied) >= EarliestDay(born)))
    {
      SetPerson(c, survivor, "died", mergedDied);
    }

    foreach (var field in new[] { "sex", "portrait" })
    {
      if (Field(survivor, field) is null && Field(merged, field) is { } value)
      {
        SetPerson(c, survivor, field, value);
      }
    }
  }

  private static void MoveDates(IntentCommandContext c, string merged, string survivor)
  {
    var command = c.Write.Command("SELECT id FROM person_dates WHERE person_id = $id UNION SELECT id FROM person_dates WHERE with_person_id = $id ORDER BY 1;");
    command.Parameters.AddWithValue("$id", merged);
    var ids = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        ids.Add(reader.GetString(0));
      }
    }

    foreach (var id in ids)
    {
      var key = IntentKey.Of(IntentTargetKind.PersonDate, id, "date");
      var value = (JsonObject)c.Write.ReadNode(key)!;
      foreach (var property in new[] { "personId", "withPersonId" })
      {
        if (value[property]?.GetValue<string>() == merged)
        {
          value[property] = survivor;
        }
      }

      c.Write.Set(key, value, personId: survivor);
    }
  }

  private static void MoveHomes(IntentCommandContext c, string merged, string survivor)
  {
    var survivorByHome = new Dictionary<string, List<(string Id, string? From, string? To)>>(StringComparer.Ordinal);
    using (var existingCmd = c.Write.Command("SELECT id, home_id, from_month, to_month FROM home_stays WHERE person_id = $id AND state = 'active' AND home_id IS NOT NULL ORDER BY id;"))
    {
      existingCmd.Parameters.AddWithValue("$id", survivor);
      using var reader = existingCmd.ExecuteReader();
      while (reader.Read())
      {
        var homeId = reader.GetString(1);
        if (!survivorByHome.TryGetValue(homeId, out var list))
        {
          list = [];
          survivorByHome[homeId] = list;
        }

        list.Add((reader.GetString(0), reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
      }
    }

    var mergedStays = new List<(string Id, string? HomeId, string? From, string? To, string? State)>();
    using (var mergedCmd = c.Write.Command("SELECT id, home_id, from_month, to_month, state FROM home_stays WHERE person_id = $id AND state IS NOT NULL ORDER BY id;"))
    {
      mergedCmd.Parameters.AddWithValue("$id", merged);
      using var reader = mergedCmd.ExecuteReader();
      while (reader.Read())
      {
        mergedStays.Add((
            reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4)));
      }
    }

    static bool StaysOverlap(string? aFrom, string? aTo, string? bFrom, string? bTo)
    {
      var s1 = People.MonthNumber.Parse(People.MonthNumber.Start(aFrom));
      var e1 = People.MonthNumber.Parse(People.MonthNumber.End(aTo));
      var s2 = People.MonthNumber.Parse(People.MonthNumber.Start(bFrom));
      var e2 = People.MonthNumber.Parse(People.MonthNumber.End(bTo));
      return (e1 is null || s2 is null || s2 <= e1) && (e2 is null || s1 is null || s1 <= e2);
    }

    static string? EarlierStart(string? a, string? b)
    {
      if (a is null || b is null)
      {
        return null;
      }

      return string.CompareOrdinal(People.MonthNumber.Start(a), People.MonthNumber.Start(b)) <= 0 ? a : b;
    }

    static string? LaterEnd(string? a, string? b)
    {
      if (a is null || b is null)
      {
        return null;
      }

      return string.CompareOrdinal(People.MonthNumber.End(a), People.MonthNumber.End(b)) >= 0 ? a : b;
    }

    foreach (var stay in mergedStays)
    {
      if (stay.State == "active" && stay.HomeId is not null)
      {
        if (!survivorByHome.TryGetValue(stay.HomeId, out var list))
        {
          list = [];
          survivorByHome[stay.HomeId] = list;
        }

        var overlappingIndices = new List<int>();
        for (var i = 0; i < list.Count; i++)
        {
          if (StaysOverlap(list[i].From, list[i].To, stay.From, stay.To))
          {
            overlappingIndices.Add(i);
          }
        }

        if (overlappingIndices.Count > 0)
        {
          // Coalesce overlapping stays into the survivor's first overlapping stay so storage never holds
          // overlapping active stays for the same person at the same place, while remaining reversible via Undo.
          var targetIndex = overlappingIndices[0];
          var target = list[targetIndex];
          var mergedFrom = EarlierStart(target.From, stay.From);
          var mergedTo = LaterEnd(target.To, stay.To);
          for (var k = 1; k < overlappingIndices.Count; k++)
          {
            var extra = list[overlappingIndices[k]];
            mergedFrom = EarlierStart(mergedFrom, extra.From);
            mergedTo = LaterEnd(mergedTo, extra.To);
          }

          if (mergedFrom != target.From)
          {
            c.Write.Set(IntentKey.Of(IntentTargetKind.HomeStay, target.Id, "from"), mergedFrom is null ? null : JsonValue.Create(mergedFrom), personId: survivor);
          }

          if (mergedTo != target.To)
          {
            c.Write.Set(IntentKey.Of(IntentTargetKind.HomeStay, target.Id, "to"), mergedTo is null ? null : JsonValue.Create(mergedTo), personId: survivor);
          }

          list[targetIndex] = (target.Id, mergedFrom, mergedTo);
          for (var k = overlappingIndices.Count - 1; k >= 1; k--)
          {
            var extra = list[overlappingIndices[k]];
            c.Write.Set(IntentKey.Of(IntentTargetKind.HomeStay, extra.Id, "state"), JsonValue.Create("removed"), personId: survivor);
            list.RemoveAt(overlappingIndices[k]);
          }

          c.Write.Set(IntentKey.Of(IntentTargetKind.HomeStay, stay.Id, "state"), JsonValue.Create("removed"), personId: survivor);
          continue;
        }

        c.Write.Set(IntentKey.Of(IntentTargetKind.HomeStay, stay.Id, "person"), JsonValue.Create(survivor), personId: survivor);
        list.Add((stay.Id, stay.From, stay.To));
      }
      else
      {
        c.Write.Set(IntentKey.Of(IntentTargetKind.HomeStay, stay.Id, "person"), JsonValue.Create(survivor), personId: survivor);
      }
    }

    foreach (var homeId in Ids(c, "SELECT home_id FROM person_home_rejections WHERE person_id = $id ORDER BY home_id;", merged))
    {
      var key = new IntentKey(IntentTargetKind.Home, homeId, merged, "member_rejection");
      c.Write.Set(key, null, personId: survivor);
      c.Write.Set(key with { TargetId2 = survivor }, new JsonObject(), personId: survivor);
    }
  }

  private static void MoveStints(IntentCommandContext c, string merged, string survivor)
  {
    foreach (var stintId in Ids(c, "SELECT id FROM workplace_stints WHERE person_id = $id AND state IS NOT NULL ORDER BY id;", merged))
    {
      c.Write.Set(IntentKey.Of(IntentTargetKind.WorkplaceStint, stintId, "person"), JsonValue.Create(survivor), personId: survivor);
    }
  }

  private static List<string> Ids(IntentCommandContext c, string sql, string id)
  {
    var command = c.Write.Command(sql);
    command.Parameters.AddWithValue("$id", id);
    var ids = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids;
  }

  private static List<IntentKey> PairKeys(IntentCommandContext c, string sql, string id, string field)
  {
    var command = c.Write.Command(sql);
    command.Parameters.AddWithValue("$id", id);
    var keys = new List<IntentKey>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      keys.Add(new IntentKey(IntentTargetKind.PersonPair, reader.GetString(0), reader.GetString(1), field));
    }

    return keys;
  }

  private static (string A, string B) PersonPair(IntentCommandContext c)
  {
    c.RequireTargetCount(2, "two persons, a and b of \"a is b's kind\"");
    var a = c.Person(c.Targets[0], IntentCommandContext.TargetField(0));
    var b = c.Person(c.Targets[1], IntentCommandContext.TargetField(1));
    return a != b ? (a, b) : throw new IntentValidationException(IntentCommandContext.TargetField(1), "A relationship links two different persons.");
  }

  private static string RequiredName(IntentPayload payload)
  {
    var name = payload.RequiredString("name", MaxNameLength);
    return name.Length > 0 ? name : throw new IntentValidationException(payload.Field("name"), "name must not be empty.");
  }

  /// <summary>A birth or death value: a year or a full date, from 1800 to this year; null or empty clears it.</summary>
  private static string? LifeDate(IntentCommandContext c, string name)
  {
    var text = c.Payload.OptionalString(name);
    if (string.IsNullOrEmpty(text))
    {
      return null;
    }

    if (!IntentText.TryParseLifeDate(text, out var year, out _) || year < FirstLifeYear || year > c.Write.NowValue.Year)
    {
      throw new IntentValidationException(c.Payload.Field(name), $"{name} must be a year (YYYY) or a date (YYYY-MM-DD) from {FirstLifeYear.ToString(CultureInfo.InvariantCulture)} to this year.");
    }

    return text;
  }

  /// <summary>A birth year alone reaches from 1 January; a death year alone reaches to 31 December.</summary>
  private static DateOnly EarliestDay(string value)
  {
    IntentText.TryParseLifeDate(value, out var year, out var date);
    return date ?? new DateOnly(year, 1, 1);
  }

  private static DateOnly LatestDay(string value)
  {
    IntentText.TryParseLifeDate(value, out var year, out var date);
    return date ?? new DateOnly(year, 12, 31);
  }

  private static void SetPerson(IntentCommandContext c, string personId, string field, JsonNode? value) =>
      c.Write.Set(IntentKey.Of(IntentTargetKind.Person, personId, field), value, personId: personId);

  /// <summary>
  /// Links a person to their record in another app. A person can have several links; a record is linked to one person,
  /// so a record another person has is refused, naming them unless they are hidden.
  /// </summary>
  private static void LinkContact(IntentCommandContext c, string personId, ContactRef contactRef)
  {
    if (LinkedPerson(c.Write, contactRef, personId) is { } other)
    {
      throw new IntentValidationException(c.Payload.Field("contactRef"), other.Hidden || other.Name is null
          ? "This contact is linked to someone else already."
          : $"This contact is linked to {other.Name} already.");
    }

    c.Write.Set(ContactKey(personId, contactRef), new JsonObject { ["contactRef"] = contactRef.ToJson() }, personId: personId);
  }

  /// <summary>Takes away a person's link to a record of another app; Undo links them again.</summary>
  private static void UnlinkContact(IntentCommandContext c, string personId, ContactRef contactRef)
  {
    var key = ContactKey(personId, contactRef);
    if (c.Write.Read(key) is null)
    {
      throw new IntentValidationException(c.Payload.Field("removeContactRef"), "The person is not linked to this contact.");
    }

    c.Write.Set(key, null, personId: personId);
  }

  private static IntentKey ContactKey(string personId, ContactRef contactRef) => IntentKey.Of(IntentTargetKind.Person, personId, $"contact:{contactRef.Key}");

  /// <summary>
  /// The person a record of another app is linked to, other than <paramref name="except"/>: the first link made, followed to
  /// the person it was merged into, of the persons that are still active. Null when there is none.
  /// </summary>
  internal static (string Id, string? Name, bool Hidden)? LinkedPerson(IntentSqlContext ctx, ContactRef contactRef, string? except = null)
  {
    var links = ctx.Command("SELECT person_id FROM person_contacts WHERE contact_key = $key ORDER BY change_id, person_id;");
    links.Parameters.AddWithValue("$key", contactRef.Key);
    var linked = new List<string>();
    using (var reader = links.ExecuteReader())
    {
      while (reader.Read())
      {
        linked.Add(reader.GetString(0));
      }
    }

    var person = ctx.Command("SELECT name, state, merged_into_person_id, hidden FROM persons WHERE id = $id;");
    foreach (var start in linked)
    {
      var id = start;
      for (var step = 0; step < 100; step++)
      {
        person.Parameters.Clear();
        person.Parameters.AddWithValue("$id", id);
        using var reader = person.ExecuteReader();
        if (!reader.Read())
        {
          break;
        }

        if (!reader.IsDBNull(2))
        {
          id = reader.GetString(2);
          continue;
        }

        if (reader.IsDBNull(1) || reader.GetString(1) != "active" || id == except)
        {
          break;
        }

        return (id, reader.IsDBNull(0) ? null : reader.GetString(0), !reader.IsDBNull(3) && reader.GetInt64(3) == 1);
      }
    }

    return null;
  }
}
