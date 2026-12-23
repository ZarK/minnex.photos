// People, faces, pets, relationships, and contact-linking capabilities across `read` and `people`.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

internal sealed partial class PhotoCapabilities
{
  private IEnumerable<PhotoCapability> PeopleReads()
  {
    yield return Read(
        "photos.people.find",
        "Find people",
        "Find the people named in the library, with how many photos each is in. Without a name it lists the people in the most photos.",
        WithPagingFields(new JsonObject
        {
          ["name"] = String("All or part of a name."),
          ["circle"] = String("Optional circle filter (such as Family, Friends, or Work)."),
          ["favourites"] = ScalarSchema("boolean", "Only people marked favourite."),
          ["contactsSearch"] = String("Optional query to search connected Minnex Contacts records."),
        }),
        Array.Empty<string>(),
        PeopleAsync,
        PeopleTag,
        PeopleListOutputSchema());

    yield return Read(
        "photos.people.get",
        "Get a person",
        "Get one person's details, aliases, circles, birth/death dates, relationships, homes, workplaces, linked contact card, and face counts.",
        new JsonObject
        {
          ["person"] = String("Person id (person_...) or name."),
          ["includeFamilyTree"] = ScalarSchema("boolean", "Include family tree centred on this person."),
          ["includeCircles"] = ScalarSchema("boolean", "Include social circles summary."),
        },
        new[] { "person" },
        PersonGetAsync,
        PeopleTag,
        ObjectSchema(new JsonObject
        {
          ["id"] = ScalarSchema("string"),
          ["name"] = ScalarSchema("string"),
          ["alsoCalled"] = ArrayOf(ScalarSchema("string")),
          ["circles"] = ArrayOf(ScalarSchema("string")),
          ["born"] = NullableString(),
          ["died"] = NullableString(),
          ["photoCount"] = ScalarSchema("integer"),
          ["relationships"] = ArrayOf(GenericRecordSchema()),
          ["dates"] = ArrayOf(GenericRecordSchema()),
          ["homes"] = ArrayOf(GenericRecordSchema()),
          ["contactCard"] = new JsonObject { ["type"] = new JsonArray("object", "null") },
          ["familyTree"] = new JsonObject { ["type"] = new JsonArray("object", "null") },
          ["circlesGraph"] = new JsonObject { ["type"] = new JsonArray("object", "null") },
        }, "id", "name"));

    yield return Read(
        "photos.people.years",
        "Photos of a person per year",
        "Count the photos of a person per year, by the person's record in another app: contact is { app, kind, id }, such as { app: contacts, kind: person, id }. Then call photos.photos.search with the person's name for the photos.",
        new JsonObject { ["contact"] = ContactReference() },
        new[] { "contact" },
        PersonYearsAsync,
        PeopleTag,
        PersonYearsOutputSchema());

    yield return Read(
        "photos.faces.list",
        "List faces, suggestions, or unknown face groups",
        "List faces belonging to a person, suggested face matches for a person, recurring unknown face groups, faces detected in a single photo, set-aside faces, or a face review batch.",
        WithPagingFields(new JsonObject
        {
          ["mode"] = EnumSchema("Face query mode (default unknownGroups).", "unknownGroups", "person", "suggestions", "item", "setAside", "reviewBatch"),
          ["person"] = String("Person id or name when mode is person or suggestions."),
          ["minnexItemId"] = String("Photo id (minnex_item_...) when mode is item."),
          ["groupId"] = String("Optional unknown group id to scope unknownGroups or reviewBatch to one unknown cluster."),
          ["kind"] = EnumSchema("Face kind for unknownGroups (person or animal) or setAside (you or lookAlikes).", "person", "animal", "you", "lookAlikes"),
          ["minDays"] = Integer("Minimum distinct capture days for unknownGroups (default 2).", 1, 1_000),
        }),
        Array.Empty<string>(),
        FacesListAsync,
        PeopleTag,
        PagedSchema(GenericRecordSchema(), extraProperties: new JsonObject
        {
          ["mode"] = ScalarSchema("string"),
        }));

    yield return Read(
        "photos.pets.list",
        "List pets",
        "List the named pets in the library with their species, cover photo, and photo counts.",
        WithPagingFields(new JsonObject
        {
          ["name"] = String("Optional case-insensitive substring filter on pet name."),
          ["species"] = String("Optional species filter (such as dog or cat)."),
        }),
        Array.Empty<string>(),
        PetsListAsync,
        PeopleTag,
        PagedSchema(GenericRecordSchema(), withTotal: true));

    yield return Read(
        "photos.pets.get",
        "Get a pet",
        "Get one pet's details, species, owners, cover photo, and photo counts.",
        new JsonObject
        {
          ["pet"] = String("Pet id (person_...) or name."),
        },
        new[] { "pet" },
        PetGetAsync,
        PeopleTag,
        ObjectSchema(new JsonObject
        {
          ["id"] = ScalarSchema("string"),
          ["name"] = ScalarSchema("string"),
          ["species"] = NullableString(),
          ["photoCount"] = ScalarSchema("integer"),
          ["coverMinnexItemId"] = NullableString(),
        }, "id", "name"));
  }

  private IEnumerable<PhotoCapability> PeopleWrites()
  {
    yield return Write(
        "photos.people.create",
        "Create a person",
        "Add a new named person to the library, optionally linked to a contact record in another app.",
        new JsonObject
        {
          ["name"] = String("Person's display name, 1 to 200 characters."),
          ["contact"] = ContactReference(),
        },
        new[] { "name" },
        PersonCreateAsync,
        PhotoPermissionGroup.People,
        PeopleTag);

    yield return Write(
        "photos.people.update",
        "Update a person, relationships, dates, or visibility",
        "Rename or edit a person's aliases, circles, life dates, portrait, favourite state, hidden state, 'me' identity, special dates, or relationship links.",
        new JsonObject
        {
          ["person"] = String("Person id (person_...) or name."),
          ["action"] = EnumSchema("Person operation (default update).", "update", "setMe", "clearMe", "setHidden", "addDate", "removeDate", "addRelation", "rejectSame", "rejectRelationSuggestion", "rejectCircleOffer", "rejectContactOffer"),
          ["name"] = NullableStringSchema("Updated display name.", 200),
          ["alsoCalled"] = StringArraySchema("An alias or nickname.", "Other names this person is called.", maxItems: 100),
          ["circles"] = StringArraySchema("A circle name such as Family, Friends, or Work.", "Circles this person belongs to.", maxItems: 100),
          ["born"] = NullableStringSchema("Birth date YYYY-MM-DD or year YYYY.", 32),
          ["died"] = NullableStringSchema("Death date YYYY-MM-DD or year YYYY.", 32),
          ["sex"] = NullableStringSchema("Optional gender marker ('f', 'm', or null).", 8),
          ["favourite"] = ScalarSchema("boolean", "Mark or unmark as favourite."),
          ["coverFaceId"] = NullableStringSchema("Portrait face id.", 200),
          ["hidden"] = ScalarSchema("boolean", "Hide or show this person's photos when action is setHidden."),
          ["date"] = Day("Date YYYY-MM-DD when action is addDate."),
          ["dateKind"] = EnumSchema("Special date kind when action is addDate.", "anniversary", "memorial", "met", "other"),
          ["label"] = String("Optional label when action is addDate."),
          ["otherPerson"] = String("Second person id or name for addDate (withPersonId), addRelation, rejectSame, or rejectRelationSuggestion."),
          ["dateId"] = String("Date record id when action is removeDate."),
          ["relationKind"] = String("Relationship kind (such as partner, parent, child, sibling, friend, colleague, or owner) for addRelation or rejectRelationSuggestion."),
          ["offerType"] = String("Offer type for rejectCircleOffer (workplace, relationship, circle) or rejectContactOffer (birthday, alias, address, workplace)."),
          ["offerValue"] = String("Offer value to reject for rejectCircleOffer or rejectContactOffer."),
        },
        new[] { "person" },
        PersonUpdateAsync,
        PhotoPermissionGroup.People,
        PeopleTag);

    yield return Write(
        "photos.people.merge",
        "Merge two person records",
        "Merge one duplicate person record into a surviving person record, combining faces, aliases, circles, dates, homes, and links.",
        new JsonObject
        {
          ["person"] = String("Duplicate person id or name to merge away."),
          ["intoPerson"] = String("Surviving person id or name to merge into."),
          ["name"] = String("Optional display name for the surviving person to keep."),
        },
        new[] { "person", "intoPerson" },
        PersonMergeAsync,
        PhotoPermissionGroup.People,
        PeopleTag,
        destructive: true);

    yield return Write(
        "photos.people.remove",
        "Remove an unused person record",
        "Remove a user-created person record that has no photos in the library.",
        new JsonObject
        {
          ["person"] = String("Person id or name to remove."),
        },
        new[] { "person" },
        PersonRemoveAsync,
        PhotoPermissionGroup.People,
        PeopleTag,
        idempotent: true,
        destructive: true);

    yield return new PhotoCapability(
        "photos.people.link",
        "Link a person to a contact",
        "Link a person of the library to their record in another app, so that photos.people.years finds them. person is a name or an id; contact is { app, kind, id }. A person can have several links. dryRun checks both and changes nothing.",
        WithWriteFields(new JsonObject
        {
          ["person"] = String("A person's name or id."),
          ["contact"] = ContactReference(),
        }),
        new[] { "person", "contact" },
        LinkPersonAsync,
        PhotoPermissionGroup.People,
        PeopleTag,
        WriteResultSchema()) { Write = true, Idempotent = true };

    yield return Write(
        "photos.people.unlink",
        "Unlink a contact or relationship from a person",
        "Remove a cross-app contact reference from a person (with contact) or remove a person-to-person relationship link (with otherPerson).",
        new JsonObject
        {
          ["person"] = String("Person id or name."),
          ["contact"] = ContactReference(),
          ["otherPerson"] = String("Other person id or name when removing a relationship link."),
        },
        new[] { "person" },
        UnlinkPersonAsync,
        PhotoPermissionGroup.People,
        PeopleTag,
        idempotent: true);

    yield return Write(
        "photos.faces.assign",
        "Assign, confirm, reject, or draw faces",
        "Confirm or assign faces to a person or pet, name an unknown face group, take faces away from a person, mark boxes not-a-face or stranger, ask again, keep faces apart, or draw a manual face region on a photo.",
        new JsonObject
        {
          ["action"] = EnumSchema("Face review operation (default assign).", "assign", "nameGroup", "takeAway", "markNotFace", "markStranger", "markKnown", "keepApart", "draw"),
          ["faceIds"] = StringArraySchema("A face id.", "Target face ids for assign, takeAway, markNotFace, markStranger, markKnown, or keepApart."),
          ["groupId"] = String("Unknown face group id when action is nameGroup."),
          ["minnexItemId"] = String("Photo id (minnex_item_...) when action is draw."),
          ["person"] = String("Person or pet id/name for assign, nameGroup, takeAway, or draw."),
          ["toPerson"] = String("Optional replacement person or pet id/name when action is takeAway."),
          ["none"] = ScalarSchema("boolean", "Clear group faces to nobody when action is nameGroup."),
          ["twins"] = ScalarSchema("boolean", "Propagate answer to twin duplicate faces (default true)."),
          ["fromFaceIds"] = StringArraySchema("A face id.", "Reference face ids to keep faceIds apart from when action is keepApart."),
          ["box"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number" }, ["minItems"] = 4, ["maxItems"] = 4, ["description"] = "Normalized [centerX, centerY, width, height] in 0..1 when action is draw." },
        },
        Array.Empty<string>(),
        FacesAssignAsync,
        PhotoPermissionGroup.People,
        PeopleTag);

    yield return Write(
        "photos.pets.create",
        "Create a pet",
        "Add a named pet (such as a dog or cat) to the library.",
        new JsonObject
        {
          ["name"] = String("Pet's name, 1 to 200 characters."),
          ["species"] = NullableStringSchema("Optional pet species (such as dog or cat).", 64),
        },
        new[] { "name" },
        PetCreateAsync,
        PhotoPermissionGroup.People,
        PeopleTag);

    yield return Write(
        "photos.pets.update",
        "Update a pet, convert between person and pet, or add/remove pet photos",
        "Rename or update a pet's species and cover photo, convert a person record to a pet (makePet) or back (makePerson), or attach/remove photos of a pet.",
        new JsonObject
        {
          ["pet"] = String("Pet (or person for makePet) id or name."),
          ["action"] = EnumSchema("Pet operation (default update).", "update", "makePet", "makePerson", "addPhotos", "removePhotos"),
          ["name"] = NullableStringSchema("Updated pet name when action is update.", 200),
          ["species"] = NullableStringSchema("Pet species (such as dog or cat) for update or makePet.", 64),
          ["coverMinnexItemId"] = NullableStringSchema("Cover photo id when action is update.", 200),
          ["minnexItemIds"] = StringArraySchema("A photo id (minnex_item_...).", "Target photo ids for addPhotos or removePhotos.", minItems: 1),
        },
        new[] { "pet" },
        PetUpdateAsync,
        PhotoPermissionGroup.People,
        PeopleTag);
  }

  private async Task<JsonObject> PeopleAsync(JsonObject arguments, CancellationToken token)
  {
    if (Optional(arguments, "contactsSearch") is { } contactsQuery)
    {
      var foundContacts = await PostAsync("/api/app/people/contacts/search", new JsonObject { ["query"] = contactsQuery }, token).ConfigureAwait(false);
      var rows = (foundContacts["contacts"] as JsonArray ?? foundContacts["items"] as JsonArray ?? new JsonArray()).DeepClone() as JsonArray ?? new JsonArray();
      return Content(new JsonObject { ["items"] = rows, ["next"] = null });
    }

    var name = Optional(arguments, "name");
    var circle = Optional(arguments, "circle");
    var favouritesOnly = OptionalBool(arguments, "favourites") == true;
    var all = (await AllPeopleAsync(token).ConfigureAwait(false))
        .Where(person => name is null || NamesOf(person).Any(candidate => Contains(candidate, name)))
        .Where(person => circle is null || (person["circles"] as JsonArray)?.Any(c => string.Equals(c?.GetValue<string>(), circle, StringComparison.OrdinalIgnoreCase)) == true)
        .Where(person => !favouritesOnly || person["favourite"]?.GetValueKind() == JsonValueKind.True)
        .OrderByDescending(person => person["photoCount"]?.GetValue<int>() ?? 0)
        .ToList();
    var offset = Offset(arguments);
    var limit = Limit(arguments);
    var people = all
        .Skip(offset)
        .Take(limit)
        .Select(person => (JsonNode)WithoutNulls(new JsonObject
        {
          ["id"] = person["id"]?.DeepClone(),
          ["name"] = person["name"]?.DeepClone(),
          ["alsoCalled"] = person["alsoCalled"] is JsonArray { Count: > 0 } also ? also.DeepClone() : null,
          ["photos"] = person["photoCount"]?.DeepClone(),
          ["firstYear"] = person["firstYear"]?.DeepClone(),
          ["lastYear"] = person["lastYear"]?.DeepClone(),
          ["born"] = person["born"]?.DeepClone(),
          ["died"] = person["died"]?.DeepClone(),
          ["relationToMe"] = person["relationToMe"]?.DeepClone(),
        }))
        .ToArray();
    return Content(new JsonObject
    {
      ["items"] = new JsonArray(people),
      ["next"] = NextCursor(offset + people.Length, all.Count),
    });
  }

  private async Task<JsonObject> PersonGetAsync(JsonObject arguments, CancellationToken token)
  {
    var personId = await ResolvePersonIdAsync(Required(arguments, "person"), "person", token).ConfigureAwait(false);
    var escaped = Uri.EscapeDataString(personId);
    var person = (JsonObject)(await GetAsync($"/api/app/people/{escaped}", token).ConfigureAwait(false)).DeepClone();
    try
    {
      person["contactCard"] = await GetAsync($"/api/app/people/{escaped}/contact-card", token).ConfigureAwait(false);
    }
    catch (CapabilityProblem problem) when (problem.Code == "not_found")
    {
    }

    if (OptionalBool(arguments, "includeFamilyTree") == true)
    {
      try
      {
        person["familyTree"] = await GetAsync($"/api/app/people/family-tree?personId={escaped}", token).ConfigureAwait(false);
      }
      catch (CapabilityProblem problem) when (problem.Code == "not_found")
      {
      }
    }

    if (OptionalBool(arguments, "includeCircles") == true)
    {
      person["circlesGraph"] = await GetAsync("/api/app/people/circles", token).ConfigureAwait(false);
    }

    return Content(person);
  }

  private async Task<JsonObject> PersonYearsAsync(JsonObject arguments, CancellationToken token)
  {
    var contact = ContactOf(arguments);
    var found = await GetAsync($"/api/app/people/by-contact?app={Uri.EscapeDataString(contact.App)}&kind={Uri.EscapeDataString(contact.Kind)}&id={Uri.EscapeDataString(contact.Id)}", token).ConfigureAwait(false);
    var person = await GetAsync($"/api/app/people/{Uri.EscapeDataString(found["personId"]!.GetValue<string>())}", token).ConfigureAwait(false);
    var years = (person["years"] as JsonArray ?? person["statistics"]?["years"] as JsonArray ?? new JsonArray())
        .OfType<JsonObject>()
        .Select(year => (JsonNode)new JsonObject { ["year"] = year["year"]?.DeepClone(), ["count"] = year["count"]?.DeepClone() })
        .ToArray();
    return Content(new JsonObject { ["person"] = found["name"]?.DeepClone(), ["years"] = new JsonArray(years) });
  }

  private async Task<JsonObject> FacesListAsync(JsonObject arguments, CancellationToken token)
  {
    var mode = Optional(arguments, "mode") ?? "unknownGroups";
    var offset = Offset(arguments);
    var limit = Limit(arguments);
    switch (mode)
    {
      case "unknownGroups":
      {
        if (Optional(arguments, "groupId") is { } groupId)
        {
          var group = await GetAsync($"/api/app/people/unknown-groups/{Uri.EscapeDataString(groupId)}?offset={offset.ToString(CultureInfo.InvariantCulture)}&limit={limit.ToString(CultureInfo.InvariantCulture)}", token).ConfigureAwait(false);
          var groupFaces = group["faces"] as JsonArray ?? new JsonArray();
          var groupTotal = group["total"]?.GetValue<int>() ?? groupFaces.Count;
          return Content(new JsonObject
          {
            ["mode"] = mode,
            ["items"] = groupFaces.DeepClone(),
            ["next"] = NextCursor(offset + groupFaces.Count, groupTotal),
          });
        }

        var kind = Optional(arguments, "kind") ?? "person";
        if (kind is not ("person" or "animal"))
        {
          throw new CapabilityProblem("kind must be person or animal when mode is unknownGroups.", field: "kind");
        }

        var minDays = Number(arguments, "minDays", 2, 1, 1_000);
        var groupsResp = await GetAsync($"/api/app/people/unknown-groups?kind={Uri.EscapeDataString(kind)}&minDays={minDays.ToString(CultureInfo.InvariantCulture)}&offset={offset.ToString(CultureInfo.InvariantCulture)}&limit={limit.ToString(CultureInfo.InvariantCulture)}", token).ConfigureAwait(false);
        var groups = groupsResp["groups"] as JsonArray ?? new JsonArray();
        var total = groupsResp["total"]?.GetValue<int>() ?? groups.Count;
        return Content(new JsonObject
        {
          ["mode"] = mode,
          ["items"] = groups.DeepClone(),
          ["next"] = NextCursor(offset + groups.Count, total),
        });
      }
      case "person":
      case "suggestions":
      {
        var rawPerson = Optional(arguments, "person") ?? throw new CapabilityProblem($"person is required when mode is {mode}.", field: "person");
        var personId = await ResolvePersonIdAsync(rawPerson, "person", token).ConfigureAwait(false);
        var suffix = mode == "person" ? "faces" : "suggestions";
        var resp = await GetAsync($"/api/app/people/{Uri.EscapeDataString(personId)}/{suffix}?offset={offset.ToString(CultureInfo.InvariantCulture)}&limit={limit.ToString(CultureInfo.InvariantCulture)}", token).ConfigureAwait(false);
        var faces = resp["faces"] as JsonArray ?? resp["suggestions"] as JsonArray ?? new JsonArray();
        var total = resp["total"]?.GetValue<int>() ?? faces.Count;
        return Content(new JsonObject
        {
          ["mode"] = mode,
          ["items"] = faces.DeepClone(),
          ["next"] = NextCursor(offset + faces.Count, total),
        });
      }
      case "item":
      {
        var itemId = Optional(arguments, "minnexItemId") ?? throw new CapabilityProblem("minnexItemId is required when mode is item.", field: "minnexItemId");
        var resp = await GetAsync($"/api/app/minnex-items/{Uri.EscapeDataString(itemId)}/faces", token).ConfigureAwait(false);
        var faces = (resp["faces"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
        var slice = faces.Skip(offset).Take(limit).Select(f => f.DeepClone()).ToArray();
        return Content(new JsonObject
        {
          ["mode"] = mode,
          ["items"] = new JsonArray(slice),
          ["next"] = NextCursor(offset + slice.Length, faces.Count),
        });
      }
      case "setAside":
      {
        var kind = Optional(arguments, "kind") ?? "you";
        if (kind is not ("you" or "lookAlikes"))
        {
          throw new CapabilityProblem("kind must be you or lookAlikes when mode is setAside.", field: "kind");
        }

        var resp = await GetAsync($"/api/app/people/set-aside?kind={Uri.EscapeDataString(kind)}&offset={offset.ToString(CultureInfo.InvariantCulture)}&limit={limit.ToString(CultureInfo.InvariantCulture)}", token).ConfigureAwait(false);
        var faces = resp["faces"] as JsonArray ?? resp["items"] as JsonArray ?? new JsonArray();
        var total = resp["total"]?.GetValue<int>() ?? faces.Count;
        return Content(new JsonObject
        {
          ["mode"] = mode,
          ["items"] = faces.DeepClone(),
          ["next"] = NextCursor(offset + faces.Count, total),
        });
      }
      case "reviewBatch":
      {
        var rawPerson = Optional(arguments, "person");
        var rawGroupId = Optional(arguments, "groupId");
        if (rawPerson is not null && rawGroupId is not null)
        {
          throw new CapabilityProblem("Specify either person or groupId when mode is reviewBatch, not both.", field: "groupId");
        }

        var body = new JsonObject { ["maxFaces"] = limit };
        if (rawPerson is not null)
        {
          body["personId"] = await ResolvePersonIdAsync(rawPerson, "person", token).ConfigureAwait(false);
        }

        if (rawGroupId is not null)
        {
          body["groupId"] = rawGroupId;
        }

        var resp = await PostAsync("/api/app/people/review-batch", body, token).ConfigureAwait(false);
        var items = resp["tiles"] as JsonArray ?? resp["faces"] as JsonArray ?? resp["batches"] as JsonArray ?? resp["items"] as JsonArray ?? new JsonArray(resp.DeepClone());
        return Content(new JsonObject
        {
          ["mode"] = mode,
          ["items"] = items.DeepClone(),
          ["next"] = null,
        });
      }
      default:
        throw new CapabilityProblem($"Unknown faces mode '{mode}'.", field: "mode");
    }
  }

  private async Task<JsonObject> PetsListAsync(JsonObject arguments, CancellationToken token)
  {
    var resp = await GetAsync("/api/app/pets", token).ConfigureAwait(false);
    var pets = (resp["pets"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
    var name = Optional(arguments, "name");
    var species = Optional(arguments, "species");
    var filtered = pets
        .Where(p => name is null || Contains(p["name"]?.GetValue<string>(), name))
        .Where(p => species is null || string.Equals(p["species"]?.GetValue<string>(), species, StringComparison.OrdinalIgnoreCase))
        .ToList();
    var offset = Offset(arguments);
    var limit = Limit(arguments);
    var slice = filtered.Skip(offset).Take(limit).Select(p => p.DeepClone()).ToArray();
    return Content(new JsonObject
    {
      ["total"] = filtered.Count,
      ["items"] = new JsonArray(slice),
      ["next"] = NextCursor(offset + slice.Length, filtered.Count),
    });
  }

  private async Task<JsonObject> PetGetAsync(JsonObject arguments, CancellationToken token)
  {
    var petId = await ResolvePetIdAsync(Required(arguments, "pet"), "pet", token).ConfigureAwait(false);
    var pet = await GetAsync($"/api/app/pets/{Uri.EscapeDataString(petId)}", token).ConfigureAwait(false);
    return Content((JsonObject)pet.DeepClone());
  }

  private async Task<string> ResolvePersonIdAsync(string nameOrId, string fieldName, CancellationToken token, IReadOnlyList<JsonObject>? cachedPeople = null)
  {
    if (nameOrId.StartsWith("person_", StringComparison.Ordinal) && !nameOrId.Contains(' ', StringComparison.Ordinal))
    {
      return nameOrId;
    }

    var people = cachedPeople ?? await AllPeopleAsync(token).ConfigureAwait(false);
    var exact = people.Where(person => person["id"]?.GetValue<string>() == nameOrId
        || NamesOf(person).Any(name => string.Equals(name, nameOrId, StringComparison.CurrentCultureIgnoreCase))).ToList();
    var found = exact.Count > 0 ? exact : people.Where(person => NamesOf(person).Any(name => Contains(name, nameOrId))).ToList();
    return found.Count switch
    {
      1 => found[0]["id"]!.GetValue<string>(),
      0 => throw new CapabilityProblem($"No person in the library is called '{nameOrId}'. Use photos.people.find.", "not_found", field: fieldName),
      _ => throw new CapabilityProblem($"More than one person matches '{nameOrId}': {string.Join(", ", found.Take(6).Select(person => $"{person["name"]} ({person["id"]})"))}. Give the id.", "invalid_input", field: fieldName),
    };
  }

  private async Task<string> ResolvePetIdAsync(string nameOrId, string fieldName, CancellationToken token)
  {
    if (nameOrId.StartsWith("person_", StringComparison.Ordinal) && !nameOrId.Contains(' ', StringComparison.Ordinal))
    {
      return nameOrId;
    }

    var resp = await GetAsync("/api/app/pets", token).ConfigureAwait(false);
    var pets = (resp["pets"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
    var exact = pets.Where(p => string.Equals(p["id"]?.GetValue<string>(), nameOrId, StringComparison.Ordinal)
        || string.Equals(p["name"]?.GetValue<string>(), nameOrId, StringComparison.CurrentCultureIgnoreCase)).ToList();
    var found = exact.Count > 0 ? exact : pets.Where(p => Contains(p["name"]?.GetValue<string>(), nameOrId)).ToList();
    return found.Count switch
    {
      1 => found[0]["id"]!.GetValue<string>(),
      0 => throw new CapabilityProblem($"No pet '{nameOrId}' exists. Use photos.pets.list.", "not_found", field: fieldName),
      _ => throw new CapabilityProblem($"Multiple pets match '{nameOrId}': {string.Join(", ", found.Take(6).Select(p => $"{p["name"]} ({p["id"]})"))}. Give the pet id.", "invalid_input", field: fieldName),
    };
  }

  private async Task<string> ResolvePersonOrPetIdAsync(string nameOrId, string fieldName, CancellationToken token, IReadOnlyList<JsonObject>? cachedPeople = null)
  {
    if (nameOrId.StartsWith("person_", StringComparison.Ordinal) && !nameOrId.Contains(' ', StringComparison.Ordinal))
    {
      return nameOrId;
    }

    try
    {
      return await ResolvePersonIdAsync(nameOrId, fieldName, token, cachedPeople).ConfigureAwait(false);
    }
    catch (CapabilityProblem problem) when (problem.Code == "not_found")
    {
      try
      {
        return await ResolvePetIdAsync(nameOrId, fieldName, token).ConfigureAwait(false);
      }
      catch (CapabilityProblem petProblem) when (petProblem.Code == "not_found")
      {
        throw new CapabilityProblem($"No person or pet '{nameOrId}' exists. Use photos.people.find or photos.pets.list.", "not_found", field: fieldName);
      }
    }
  }

  private Task<JsonObject> PersonCreateAsync(JsonObject arguments, CancellationToken token)
  {
    var payload = new JsonObject { ["name"] = Required(arguments, "name") };
    if (arguments["contact"] is not null)
    {
      payload["contactRef"] = ContactOf(arguments).ToJson();
    }

    return IntentAsync("photos.people.create", "people.create", Array.Empty<string>(), payload, arguments, token, surface: "people_page", mapField: f => f == "contactRef" ? "contact" : f);
  }

  private async Task<JsonObject> PersonUpdateAsync(JsonObject arguments, CancellationToken token)
  {
    var personId = await ResolvePersonOrPetIdAsync(Required(arguments, "person"), "person", token).ConfigureAwait(false);
    var action = Optional(arguments, "action") ?? "update";
    switch (action)
    {
      case "update":
      {
        var payload = CopyKnownFields(arguments, "name", "alsoCalled", "circles", "born", "died", "sex", "favourite", "coverFaceId");
        return await IntentAsync("photos.people.update", "people.update", new[] { personId }, payload, arguments, token, surface: "person_page", mapField: f => MapSingleTargetField("person", f)).ConfigureAwait(false);
      }
      case "setMe":
        return await IntentAsync("photos.people.update", "people.setMe", new[] { personId }, new JsonObject(), arguments, token, surface: "settings", mapField: f => MapSingleTargetField("person", f)).ConfigureAwait(false);
      case "clearMe":
        return await IntentAsync("photos.people.update", "people.clearMe", Array.Empty<string>(), new JsonObject(), arguments, token, surface: "person_page").ConfigureAwait(false);
      case "setHidden":
      {
        var hidden = OptionalBool(arguments, "hidden") ?? throw new CapabilityProblem("hidden (true or false) is required when action is setHidden.", field: "hidden");
        return await IntentAsync("photos.people.update", "setPersonHidden", new[] { personId }, new JsonObject { ["hidden"] = hidden }, arguments, token, surface: "person_page", mapField: f => MapSingleTargetField("person", f)).ConfigureAwait(false);
      }
      case "addDate":
      {
        var payload = new JsonObject
        {
          ["date"] = Optional(arguments, "date") ?? throw new CapabilityProblem("date (YYYY-MM-DD) is required when action is addDate.", field: "date"),
          ["kind"] = Optional(arguments, "dateKind") ?? throw new CapabilityProblem("dateKind is required when action is addDate.", field: "dateKind"),
        };
        if (Optional(arguments, "label") is { } lbl)
        {
          payload["label"] = lbl;
        }

        if (Optional(arguments, "otherPerson") is { } rawOther)
        {
          payload["withPersonId"] = await ResolvePersonIdAsync(rawOther, "otherPerson", token).ConfigureAwait(false);
        }

        return await IntentAsync(
            "photos.people.update",
            "dates.add",
            new[] { personId },
            payload,
            arguments,
            token,
            surface: "person_page",
            mapField: f => f == "kind" ? "dateKind" : f == "withPersonId" ? "otherPerson" : MapSingleTargetField("person", f)).ConfigureAwait(false);
      }
      case "removeDate":
      {
        var dateId = Optional(arguments, "dateId") ?? throw new CapabilityProblem("dateId is required when action is removeDate.", field: "dateId");
        return await IntentAsync("photos.people.update", "dates.remove", new[] { personId }, new JsonObject { ["dateId"] = dateId }, arguments, token, surface: "person_page", mapField: f => MapSingleTargetField("person", f)).ConfigureAwait(false);
      }
      case "addRelation":
      case "rejectRelationSuggestion":
      {
        var rawOther = Optional(arguments, "otherPerson") ?? throw new CapabilityProblem($"otherPerson is required when action is {action}.", field: "otherPerson");
        var otherId = await ResolvePersonOrPetIdAsync(rawOther, "otherPerson", token).ConfigureAwait(false);
        var relKind = Optional(arguments, "relationKind") ?? throw new CapabilityProblem($"relationKind is required when action is {action}.", field: "relationKind");
        var cmd = action == "addRelation" ? "links.add" : "links.rejectSuggestion";
        return await IntentAsync(
            "photos.people.update",
            cmd,
            new[] { personId, otherId },
            new JsonObject { ["kind"] = relKind },
            arguments,
            token,
            surface: "person_page",
            mapField: f => f == "kind" ? "relationKind" : f == "targets[1]" ? "otherPerson" : MapSingleTargetField("person", f)).ConfigureAwait(false);
      }
      case "rejectSame":
      {
        var rawOther = Optional(arguments, "otherPerson") ?? throw new CapabilityProblem("otherPerson is required when action is rejectSame.", field: "otherPerson");
        var otherId = await ResolvePersonIdAsync(rawOther, "otherPerson", token).ConfigureAwait(false);
        return await IntentAsync(
            "photos.people.update",
            "people.rejectSame",
            new[] { personId, otherId },
            new JsonObject(),
            arguments,
            token,
            surface: "people_page",
            mapField: f => f == "targets[1]" ? "otherPerson" : MapSingleTargetField("person", f)).ConfigureAwait(false);
      }
      case "rejectCircleOffer":
      case "rejectContactOffer":
      {
        var offerType = Optional(arguments, "offerType") ?? throw new CapabilityProblem($"offerType is required when action is {action}.", field: "offerType");
        var offerValue = Optional(arguments, "offerValue") ?? throw new CapabilityProblem($"offerValue is required when action is {action}.", field: "offerValue");
        var cmd = action == "rejectCircleOffer" ? "circles.rejectOffer" : "people.rejectContactOffer";
        return await IntentAsync(
            "photos.people.update",
            cmd,
            new[] { personId },
            new JsonObject { ["type"] = offerType, ["value"] = offerValue },
            arguments,
            token,
            surface: "person_page",
            mapField: f => f == "type" ? "offerType" : f == "value" ? "offerValue" : MapSingleTargetField("person", f)).ConfigureAwait(false);
      }
      default:
        throw new CapabilityProblem($"Unknown people.update action '{action}'.", field: "action");
    }
  }

  private async Task<JsonObject> PersonMergeAsync(JsonObject arguments, CancellationToken token)
  {
    var rawMerged = Required(arguments, "person");
    var rawInto = Required(arguments, "intoPerson");
    var needsList = (!rawMerged.StartsWith("person_", StringComparison.Ordinal) || rawMerged.Contains(' ', StringComparison.Ordinal))
        || (!rawInto.StartsWith("person_", StringComparison.Ordinal) || rawInto.Contains(' ', StringComparison.Ordinal));
    var cachedPeople = needsList ? await AllPeopleAsync(token).ConfigureAwait(false) : null;
    var mergedId = await ResolvePersonIdAsync(rawMerged, "person", token, cachedPeople).ConfigureAwait(false);
    var intoId = await ResolvePersonIdAsync(rawInto, "intoPerson", token, cachedPeople).ConfigureAwait(false);
    var payload = new JsonObject { ["intoPersonId"] = intoId };
    if (Optional(arguments, "name") is { } chosenName)
    {
      payload["name"] = chosenName;
    }

    return await IntentAsync(
        "photos.people.merge",
        "people.merge",
        new[] { mergedId },
        payload,
        arguments,
        token,
        surface: "people_page",
        mapField: f => f == "intoPersonId" ? "intoPerson" : MapSingleTargetField("person", f)).ConfigureAwait(false);
  }

  private async Task<JsonObject> PersonRemoveAsync(JsonObject arguments, CancellationToken token)
  {
    var personId = await ResolvePersonOrPetIdAsync(Required(arguments, "person"), "person", token).ConfigureAwait(false);
    return await IntentAsync(
        "photos.people.remove",
        "people.remove",
        new[] { personId },
        new JsonObject(),
        arguments,
        token,
        surface: "person_page",
        mapField: f => MapSingleTargetField("person", f)).ConfigureAwait(false);
  }

  private async Task<JsonObject> LinkPersonAsync(JsonObject arguments, CancellationToken token)
  {
    var contact = ContactOf(arguments);
    var personId = await ResolvePersonIdAsync(Required(arguments, "person"), "person", token).ConfigureAwait(false);
    var dryRun = IsDryRun(arguments);
    return await IntentAsync(
        "photos.people.link",
        "people.update",
        new[] { personId },
        new JsonObject { ["contactRef"] = contact.ToJson() },
        arguments,
        token,
        surface: "engine",
        label: dryRun ? $"The person can be linked to {contact.Key}" : $"The person is linked to {contact.Key}",
        mapField: f => f == "contactRef" ? "contact" : MapSingleTargetField("person", f)).ConfigureAwait(false);
  }

  private async Task<JsonObject> UnlinkPersonAsync(JsonObject arguments, CancellationToken token)
  {
    var personId = await ResolvePersonOrPetIdAsync(Required(arguments, "person"), "person", token).ConfigureAwait(false);
    var hasContact = arguments["contact"] is not null;
    var hasOther = Optional(arguments, "otherPerson") is not null;
    if (hasContact == hasOther)
    {
      throw new CapabilityProblem("Provide either contact (cross-app contact reference) or otherPerson (relationship link) to unlink.", field: "contact");
    }

    if (hasContact)
    {
      var contact = ContactOf(arguments);
      return await IntentAsync(
          "photos.people.unlink",
          "people.update",
          new[] { personId },
          new JsonObject { ["removeContactRef"] = contact.ToJson() },
          arguments,
          token,
          surface: "person_page",
          mapField: f => f == "removeContactRef" ? "contact" : MapSingleTargetField("person", f)).ConfigureAwait(false);
    }

    var otherId = await ResolvePersonOrPetIdAsync(Required(arguments, "otherPerson"), "otherPerson", token).ConfigureAwait(false);
    return await IntentAsync(
        "photos.people.unlink",
        "links.remove",
        new[] { personId, otherId },
        new JsonObject(),
        arguments,
        token,
        surface: "person_page",
        mapField: f => f == "targets[1]" ? "otherPerson" : MapSingleTargetField("person", f)).ConfigureAwait(false);
  }

  private async Task<JsonObject> FacesAssignAsync(JsonObject arguments, CancellationToken token)
  {
    var action = Optional(arguments, "action") ?? "assign";
    switch (action)
    {
      case "assign":
      {
        var faceIds = RequiredStrings(arguments, "faceIds");
        var rawPerson = Optional(arguments, "person") ?? throw new CapabilityProblem("person is required when action is assign.", field: "person");
        var personId = await ResolvePersonOrPetIdAsync(rawPerson, "person", token).ConfigureAwait(false);
        var payload = new JsonObject { ["personId"] = personId };
        if (OptionalBool(arguments, "twins") is { } twins)
        {
          payload["twins"] = twins;
        }

        return await IntentAsync(
            "photos.faces.assign",
            "faces.assign",
            faceIds,
            payload,
            arguments,
            token,
            surface: "face_review",
            mapField: f => f == "personId" ? "person" : MapTargetsArrayField("faceIds", f)).ConfigureAwait(false);
      }
      case "nameGroup":
      {
        var groupId = Optional(arguments, "groupId") ?? throw new CapabilityProblem("groupId is required when action is nameGroup.", field: "groupId");
        var none = OptionalBool(arguments, "none") == true;
        var payload = new JsonObject();
        if (none)
        {
          payload["none"] = true;
        }
        else
        {
          var rawPerson = Optional(arguments, "person") ?? throw new CapabilityProblem("person (or none: true) is required when action is nameGroup.", field: "person");
          payload["personId"] = await ResolvePersonOrPetIdAsync(rawPerson, "person", token).ConfigureAwait(false);
        }

        if (OptionalBool(arguments, "twins") is { } twins)
        {
          payload["twins"] = twins;
        }

        return await IntentAsync(
            "photos.faces.assign",
            "faces.nameGroup",
            new[] { groupId },
            payload,
            arguments,
            token,
            surface: "people_page",
            mapField: f => f == "personId" ? "person" : MapSingleTargetField("groupId", f)).ConfigureAwait(false);
      }
      case "takeAway":
      {
        var faceIds = RequiredStrings(arguments, "faceIds");
        var rawPerson = Optional(arguments, "person") ?? throw new CapabilityProblem("person is required when action is takeAway.", field: "person");
        var payload = new JsonObject { ["personId"] = await ResolvePersonOrPetIdAsync(rawPerson, "person", token).ConfigureAwait(false) };
        if (Optional(arguments, "toPerson") is { } rawTo)
        {
          payload["toPersonId"] = await ResolvePersonOrPetIdAsync(rawTo, "toPerson", token).ConfigureAwait(false);
        }

        if (OptionalBool(arguments, "twins") is { } twins)
        {
          payload["twins"] = twins;
        }

        return await IntentAsync(
            "photos.faces.assign",
            "faces.takeAway",
            faceIds,
            payload,
            arguments,
            token,
            surface: "face_review",
            mapField: f => f == "personId" ? "person" : f == "toPersonId" ? "toPerson" : MapTargetsArrayField("faceIds", f)).ConfigureAwait(false);
      }
      case "markNotFace":
      case "markStranger":
      case "markKnown":
      {
        var faceIds = RequiredStrings(arguments, "faceIds");
        var payload = CopyKnownFields(arguments, "twins");
        var faceCommand = action switch
        {
          "markNotFace" => "faces.markNotFace",
          "markStranger" => "faces.markStranger",
          _ => "faces.markKnown",
        };
        return await IntentAsync(
            "photos.faces.assign",
            faceCommand,
            faceIds,
            payload,
            arguments,
            token,
            surface: "face_review",
            mapField: f => MapTargetsArrayField("faceIds", f)).ConfigureAwait(false);
      }
      case "keepApart":
      {
        var faceIds = RequiredStrings(arguments, "faceIds");
        var payload = new JsonObject();
        if (OptionalStrings(arguments, "fromFaceIds") is { Count: > 0 } fromIds)
        {
          payload["from"] = new JsonArray(fromIds.Select(i => (JsonNode)i).ToArray());
        }

        return await IntentAsync(
            "photos.faces.assign",
            "faces.keepApart",
            faceIds,
            payload,
            arguments,
            token,
            surface: "face_review",
            mapField: f => f == "from" ? "fromFaceIds" : MapTargetsArrayField("faceIds", f)).ConfigureAwait(false);
      }
      case "draw":
      {
        var itemId = Optional(arguments, "minnexItemId") ?? throw new CapabilityProblem("minnexItemId is required when action is draw.", field: "minnexItemId");
        var rawPerson = Optional(arguments, "person") ?? throw new CapabilityProblem("person is required when action is draw.", field: "person");
        if (arguments["box"] is not JsonArray box || box.Count != 4)
        {
          throw new CapabilityProblem("box must be a 4-number array [centerX, centerY, width, height] when action is draw.", field: "box");
        }

        var personId = await ResolvePersonOrPetIdAsync(rawPerson, "person", token).ConfigureAwait(false);
        return await IntentAsync(
            "photos.faces.assign",
            "faces.draw",
            new[] { itemId },
            new JsonObject { ["personId"] = personId, ["box"] = box.DeepClone() },
            arguments,
            token,
            surface: "photo_faces",
            mapField: f => f == "personId" ? "person" : MapSingleTargetField("minnexItemId", f)).ConfigureAwait(false);
      }
      default:
        throw new CapabilityProblem($"Unknown faces action '{action}'.", field: "action");
    }
  }

  private Task<JsonObject> PetCreateAsync(JsonObject arguments, CancellationToken token)
  {
    var payload = CopyKnownFields(arguments, "name", "species");
    return IntentAsync("photos.pets.create", "pets.create", Array.Empty<string>(), payload, arguments, token, surface: "people_page");
  }

  private async Task<JsonObject> PetUpdateAsync(JsonObject arguments, CancellationToken token)
  {
    var action = Optional(arguments, "action") ?? "update";
    var rawPet = Required(arguments, "pet");
    switch (action)
    {
      case "update":
      {
        var petId = await ResolvePetIdAsync(rawPet, "pet", token).ConfigureAwait(false);
        var payload = CopyKnownFields(arguments, "name", "species", "coverMinnexItemId");
        return await IntentAsync("photos.pets.update", "people.update", new[] { petId }, payload, arguments, token, surface: "person_page", mapField: f => MapSingleTargetField("pet", f)).ConfigureAwait(false);
      }
      case "makePet":
      {
        var personId = await ResolvePersonOrPetIdAsync(rawPet, "pet", token).ConfigureAwait(false);
        var payload = CopyKnownFields(arguments, "species");
        return await IntentAsync("photos.pets.update", "people.makePet", new[] { personId }, payload, arguments, token, surface: "person_page", mapField: f => MapSingleTargetField("pet", f)).ConfigureAwait(false);
      }
      case "makePerson":
      {
        var petId = await ResolvePetIdAsync(rawPet, "pet", token).ConfigureAwait(false);
        return await IntentAsync("photos.pets.update", "pets.makePerson", new[] { petId }, new JsonObject(), arguments, token, surface: "person_page", mapField: f => MapSingleTargetField("pet", f)).ConfigureAwait(false);
      }
      case "addPhotos":
      case "removePhotos":
      {
        var petId = await ResolvePetIdAsync(rawPet, "pet", token).ConfigureAwait(false);
        var items = RequiredStrings(arguments, "minnexItemIds");
        var petCommand = action == "addPhotos" ? "pets.addPhotos" : "pets.removePhotos";
        return await IntentAsync(
            "photos.pets.update",
            petCommand,
            items,
            new JsonObject { ["petId"] = petId },
            arguments,
            token,
            surface: "photo_faces",
            mapField: f => f == "petId" ? "pet" : MapTargetsArrayField("minnexItemIds", f)).ConfigureAwait(false);
      }
      default:
        throw new CapabilityProblem($"Unknown pet action '{action}'.", field: "action");
    }
  }
}
