using System.Globalization;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Homes, workplaces and places people go (engine contract 4.3.13): the records "What is this
/// place?", the About tab and the photo view write. They are pure intent records; whose place a
/// photo was taken at is derived from them.
/// </summary>
internal static class IntentPlaceCommands
{
  public static readonly string[] HomeKinds = { "home", "cabin", "work", "school", "other" };
  public static readonly string[] WorkplaceTypes = { "employer", "client", "own", "school" };
  public static readonly string[] SiteKinds = { "office", "cabin", "other" };
  public static readonly string[] VenueKinds = { "bar", "restaurant", "cafe", "shop", "sport", "culture", "hotel", "airport", "other", "area" };

  /// <summary>The radius of a home record of each kind when none is given, in metres.</summary>
  private static readonly Dictionary<string, double> HomeRadius = new(StringComparer.Ordinal)
  {
    ["home"] = 80,
    ["cabin"] = 150,
    ["work"] = 150,
    ["school"] = 200,
    ["other"] = 120,
  };

  private const double MinRadius = 20;
  private const double MaxRadius = 2_000;

  /// <summary>A place people go keeps at most this radius; an area keeps the one drawn.</summary>
  private const double MaxVenueRadius = 90;
  private const double DefaultVenueRadius = 60;
  private const double DefaultAreaRadius = 500;

  /// <summary>A new office of a workplace is added only when none of its places lies this close.</summary>
  private const double OfficeSpacingMetres = 150;
  private const double MinOfficeRadius = 120;
  private const double DefaultOfficeRadius = 150;

  private const int MaxChildAge = 18;

  /// <summary>
  /// Why a pet is refused as the person of a home or a workplace, or as a member of a home: the homes say whose place a
  /// photo was taken at and place the school region, and a stint says where a person worked, which are people's only.
  /// </summary>
  private const string NoPetPlace = "A pet has no home or workplace of its own.";

  public static void AddHome(IntentCommandContext c)
  {
    c.Payload.AllowOnly("homeId", "kind", "location", "radius", "label", "from", "to", "stays", "makeRoom");
    if (c.Targets.Count > 1)
    {
      throw new IntentValidationException("targets", "homes.add takes at most one target person.");
    }

    var primaryPerson = c.Targets.Count == 1 ? c.HumanPerson(c.Targets[0], IntentCommandContext.TargetField(0), NoPetPlace) : null;
    var existingHomeId = c.Payload.OptionalString("homeId") is { Length: > 0 } requestedHomeId
        ? c.Entity(IntentTargetKind.Home, requestedHomeId, c.Payload.Field("homeId"))
        : null;
    var extraStays = c.Payload.OptionalObjects("stays") ?? Array.Empty<IntentPayload>();
    if (primaryPerson is null && extraStays.Count == 0)
    {
      throw new IntentValidationException("targets", "Provide a person target or at least one stay in payload.stays.");
    }

    string homeId;
    string kind;
    var labelText = c.Payload.OptionalString("label", 200) is { Length: > 0 } rawLabel ? rawLabel : null;
    if (existingHomeId is not null)
    {
      homeId = existingHomeId;
      kind = c.EntityField(IntentTargetKind.Home, homeId, "kind")?.GetValue<string>() ?? "home";
      if (labelText is not null && string.IsNullOrEmpty(c.EntityField(IntentTargetKind.Home, homeId, "label")?.GetValue<string>()))
      {
        SetField(c, IntentTargetKind.Home, homeId, "label", labelText, primaryPerson);
      }
    }
    else
    {
      homeId = c.Write.NewId("home");
      kind = c.Payload.RequiredChoice("kind", HomeKinds);
      var firstPerson = primaryPerson ?? c.HumanPerson(extraStays[0].RequiredString("personId"), extraStays[0].Field("personId"), NoPetPlace);
      SetField(c, IntentTargetKind.Home, homeId, "state", "active", firstPerson);
      SetField(c, IntentTargetKind.Home, homeId, "kind", kind, firstPerson);
      SetField(c, IntentTargetKind.Home, homeId, "label", labelText, firstPerson);
      if (c.Payload.OptionalLocation("location") is { } location)
      {
        SetField(c, IntentTargetKind.Home, homeId, "location", new JsonObject { ["lat"] = location.Lat, ["lon"] = location.Lon }, firstPerson);
      }

      SetField(c, IntentTargetKind.Home, homeId, "radius", c.Payload.OptionalNumber("radius", MinRadius, MaxRadius) ?? HomeRadius[kind], firstPerson);
    }

    var createdStayIds = new List<string>();
    (string? From, string? To) primaryPeriod = default;
    if (primaryPerson is not null)
    {
      primaryPeriod = Period(c.Payload, null, null);
      ValidateLifespan(c, primaryPerson, primaryPeriod.From, primaryPeriod.To, c.Payload, requireEndWhenDied: true, checkFrom: true, checkTo: true);
      createdStayIds.Add(CreateStay(c, homeId, primaryPerson, primaryPeriod.From, primaryPeriod.To));
    }

    foreach (var stay in extraStays)
    {
      stay.AllowOnly("personId", "from", "to");
      var personId = c.HumanPerson(stay.RequiredString("personId"), stay.Field("personId"), NoPetPlace);
      var (stayFrom, stayTo) = Period(stay, null, null);
      ValidateLifespan(c, personId, stayFrom, stayTo, stay, requireEndWhenDied: true, checkFrom: true, checkTo: true);
      createdStayIds.Add(CreateStay(c, homeId, personId, stayFrom, stayTo));
    }

    ValidateDisjointStaysAtHome(c, homeId, c.Payload.Field("stays"));

    var makeRoom = c.Payload.OptionalBoolean("makeRoom") ?? (existingHomeId is null && primaryPerson is not null && kind == "home");
    if (makeRoom && kind == "home" && primaryPerson is not null)
    {
      MakeRoom(c, primaryPerson, homeId, createdStayIds[0], primaryPeriod.From, primaryPeriod.To);
    }

    c.Write.AddCreated("homeId", homeId);
    if (createdStayIds.Count > 0)
    {
      c.Write.AddCreated("stayId", createdStayIds[0]);
      c.Write.AddCreated("stayIds", new JsonArray(createdStayIds.Select(id => (JsonNode?)id).ToArray()));
    }

    c.Label = existingHomeId is not null ? "Stay added" : $"{KindWord(kind)} added";
    c.Write.Queue(IntentWriteKind.Homes);
  }

  public static void UpdateHome(IntentCommandContext c)
  {
    c.Payload.AllowOnly("kind", "location", "radius", "label", "from", "to", "addStays", "stays", "removeStays", "makeRoom");
    c.RequireTargetCount(1, "a home");
    var homeId = c.Entity(IntentTargetKind.Home, c.Targets[0], IntentCommandContext.TargetField(0));
    var kind = c.Payload.OptionalChoice("kind", HomeKinds) ?? c.EntityField(IntentTargetKind.Home, homeId, "kind")?.GetValue<string>() ?? "home";
    var firstResident = ActiveHomeStays(c, homeId).FirstOrDefault().PersonId;
    var placeChanged = false;
    if (c.Payload.Has("kind"))
    {
      SetField(c, IntentTargetKind.Home, homeId, "kind", kind, firstResident);
      placeChanged = true;
    }

    if (c.Payload.Has("label"))
    {
      SetField(c, IntentTargetKind.Home, homeId, "label", c.Payload.OptionalString("label", 200) is { Length: > 0 } label ? label : null, firstResident);
      placeChanged = true;
    }

    if (c.Payload.Has("location"))
    {
      SetField(c, IntentTargetKind.Home, homeId, "location", c.Payload.OptionalLocation("location") is { } location ? new JsonObject { ["lat"] = location.Lat, ["lon"] = location.Lon } : null, firstResident);
      placeChanged = true;
    }

    if (c.Payload.OptionalNumber("radius", MinRadius, MaxRadius) is { } radius)
    {
      SetField(c, IntentTargetKind.Home, homeId, "radius", radius, firstResident);
      placeChanged = true;
    }

    var createdStayIds = new List<string>();
    var addedStays = c.Payload.OptionalObjects("addStays") ?? Array.Empty<IntentPayload>();
    foreach (var stay in addedStays)
    {
      stay.AllowOnly("personId", "from", "to");
      var personId = c.HumanPerson(stay.RequiredString("personId"), stay.Field("personId"), NoPetPlace);
      var (stayFrom, stayTo) = Period(stay, null, null);
      ValidateLifespan(c, personId, stayFrom, stayTo, stay, requireEndWhenDied: true, checkFrom: true, checkTo: true);
      createdStayIds.Add(CreateStay(c, homeId, personId, stayFrom, stayTo));
    }

    if (c.Payload.Has("from") || c.Payload.Has("to"))
    {
      if (c.Payload.Has("stays"))
      {
        throw new IntentValidationException(c.Payload.Field("stays"), "Use either stays or top-level from/to, not both.");
      }

      var currentStays = ActiveHomeStays(c, homeId);
      if (currentStays.Count != 1)
      {
        throw new IntentValidationException(c.Payload.Field("stays"), "Specify stays when updating dates on a shared home.");
      }

      var only = currentStays[0];
      var (from, to) = Period(c.Payload, only.From, only.To);
      ValidateLifespan(c, only.PersonId, from, to, c.Payload, requireEndWhenDied: c.Payload.Has("to"), checkFrom: c.Payload.Has("from"), checkTo: c.Payload.Has("to"));
      SetField(c, IntentTargetKind.HomeStay, only.Id, "from", from, only.PersonId);
      SetField(c, IntentTargetKind.HomeStay, only.Id, "to", to, only.PersonId);
      if (c.Payload.OptionalBoolean("makeRoom") == true && kind == "home")
      {
        MakeRoom(c, only.PersonId, homeId, only.Id, from, to);
      }
    }

    var updatedStays = c.Payload.OptionalObjects("stays") ?? Array.Empty<IntentPayload>();
    foreach (var stay in updatedStays)
    {
      stay.AllowOnly("stayId", "from", "to");
      var stayId = OwnedHomeStay(c, stay.RequiredString("stayId"), homeId, stay.Field("stayId"));
      var personId = c.EntityField(IntentTargetKind.HomeStay, stayId, "person")!.GetValue<string>();
      var (from, to) = Period(
          stay,
          c.EntityField(IntentTargetKind.HomeStay, stayId, "from")?.GetValue<string>(),
          c.EntityField(IntentTargetKind.HomeStay, stayId, "to")?.GetValue<string>());
      ValidateLifespan(c, personId, from, to, stay, requireEndWhenDied: stay.Has("to"), checkFrom: stay.Has("from"), checkTo: stay.Has("to"));
      SetField(c, IntentTargetKind.HomeStay, stayId, "from", from, personId);
      SetField(c, IntentTargetKind.HomeStay, stayId, "to", to, personId);
      if (c.Payload.OptionalBoolean("makeRoom") == true && kind == "home")
      {
        MakeRoom(c, personId, homeId, stayId, from, to);
      }
    }

    var removeStays = c.Payload.OptionalStrings("removeStays") ?? Array.Empty<string>();
    for (var index = 0; index < removeStays.Count; index++)
    {
      var stayId = OwnedHomeStay(c, removeStays[index], homeId, $"{c.Payload.Field("removeStays")}[{index.ToString(CultureInfo.InvariantCulture)}]");
      var personId = c.EntityField(IntentTargetKind.HomeStay, stayId, "person")?.GetValue<string>();
      SetField(c, IntentTargetKind.HomeStay, stayId, "state", "removed", personId);
    }

    if (removeStays.Count > 0 && ActiveHomeStays(c, homeId).Count == 0)
    {
      SetField(c, IntentTargetKind.Home, homeId, "state", "removed", firstResident);
    }
    else
    {
      ValidateDisjointStaysAtHome(c, homeId, c.Payload.Field("stays"));
    }

    if (createdStayIds.Count > 0)
    {
      c.Write.AddCreated("stayId", createdStayIds[0]);
      c.Write.AddCreated("stayIds", new JsonArray(createdStayIds.Select(id => (JsonNode?)id).ToArray()));
    }

    if (removeStays.Count > 0 && !placeChanged && addedStays.Count == 0 && updatedStays.Count == 0)
    {
      c.Action = "home.remove_stay";
      c.Label = "Stay removed";
    }
    else
    {
      c.Label = $"{KindWord(kind)} changed";
    }

    c.Write.Queue(IntentWriteKind.Homes);
  }

  public static void RemoveHome(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    c.RequireTargetCount(1, "a home");
    var homeId = c.Entity(IntentTargetKind.Home, c.Targets[0], IntentCommandContext.TargetField(0));
    var activeStays = ActiveHomeStays(c, homeId);
    var firstResident = activeStays.FirstOrDefault().PersonId;
    SetField(c, IntentTargetKind.Home, homeId, "state", "removed", firstResident);
    foreach (var stay in activeStays)
    {
      SetField(c, IntentTargetKind.HomeStay, stay.Id, "state", "removed", stay.PersonId);
    }

    c.Label = "Place removed";
    c.Write.Queue(IntentWriteKind.Homes);
  }

  public static void RejectHomeMember(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    c.RequireTargetCount(2, "a home and the person who did not live there");
    var homeId = c.Entity(IntentTargetKind.Home, c.Targets[0], IntentCommandContext.TargetField(0));
    var personId = c.Person(c.Targets[1], IntentCommandContext.TargetField(1));
    c.Write.Set(new IntentKey(IntentTargetKind.Home, homeId, personId, "member_rejection"), new JsonObject(), personId: personId);
    c.Label = "Won’t be suggested again";
    c.Write.Queue(IntentWriteKind.Homes);
  }

  public static void AddWorkplace(IntentCommandContext c)
  {
    c.Payload.AllowOnly("name", "type", "offices", "people");
    c.RequireTargetCount(0, string.Empty);
    var name = RequiredName(c.Payload, "name");
    var workplaceId = c.Write.NewId("workplace");
    SetField(c, IntentTargetKind.Workplace, workplaceId, "state", "active");
    SetField(c, IntentTargetKind.Workplace, workplaceId, "name", name);
    SetField(c, IntentTargetKind.Workplace, workplaceId, "type", c.Payload.OptionalChoice("type", WorkplaceTypes) ?? "employer");
    AddOffices(c, workplaceId);
    var people = AddStints(c, workplaceId);
    c.Write.AddCreated("workplaceId", workplaceId);
    c.Label = people == 0 ? $"{name} added" : $"{name} added, with {IntentCommandContext.Count(people, "person", "people")}";
    c.Write.Queue(IntentWriteKind.Homes);
  }

  public static void UpdateWorkplace(IntentCommandContext c)
  {
    c.Payload.AllowOnly("name", "type", "offices", "people", "stints", "removeStints", "removeOffices");
    c.RequireTargetCount(1, "a workplace");
    var workplaceId = c.Entity(IntentTargetKind.Workplace, c.Targets[0], IntentCommandContext.TargetField(0));
    if (c.Payload.Has("name"))
    {
      SetField(c, IntentTargetKind.Workplace, workplaceId, "name", RequiredName(c.Payload, "name"));
    }

    if (c.Payload.OptionalChoice("type", WorkplaceTypes) is { } type)
    {
      SetField(c, IntentTargetKind.Workplace, workplaceId, "type", type);
    }

    AddOffices(c, workplaceId);
    AddStints(c, workplaceId);
    foreach (var stint in c.Payload.OptionalObjects("stints") ?? Array.Empty<IntentPayload>())
    {
      // Editing a stint changes only that stint's start and end.
      stint.AllowOnly("stintId", "from", "to");
      var stintId = OwnedPart(c, IntentTargetKind.WorkplaceStint, stint.RequiredString("stintId"), workplaceId, stint.Field("stintId"));
      var person = c.EntityField(IntentTargetKind.WorkplaceStint, stintId, "person")?.GetValue<string>();
      var (from, to) = Period(stint, c.EntityField(IntentTargetKind.WorkplaceStint, stintId, "from")?.GetValue<string>(), c.EntityField(IntentTargetKind.WorkplaceStint, stintId, "to")?.GetValue<string>());
      if (person is not null)
      {
        ValidateLifespan(c, person, from, to, stint, requireEndWhenDied: stint.Has("to"), checkFrom: stint.Has("from"), checkTo: stint.Has("to"));
      }

      SetField(c, IntentTargetKind.WorkplaceStint, stintId, "from", from, person);
      SetField(c, IntentTargetKind.WorkplaceStint, stintId, "to", to, person);
    }

    var removeStints = c.Payload.OptionalStrings("removeStints") ?? Array.Empty<string>();
    for (var index = 0; index < removeStints.Count; index++)
    {
      var stintId = OwnedPart(c, IntentTargetKind.WorkplaceStint, removeStints[index], workplaceId, $"{c.Payload.Field("removeStints")}[{index.ToString(CultureInfo.InvariantCulture)}]");
      SetField(c, IntentTargetKind.WorkplaceStint, stintId, "state", "removed", c.EntityField(IntentTargetKind.WorkplaceStint, stintId, "person")?.GetValue<string>());
      c.Action = "workplace.remove_stint";
    }

    var removeOffices = c.Payload.OptionalStrings("removeOffices") ?? Array.Empty<string>();
    for (var index = 0; index < removeOffices.Count; index++)
    {
      var siteId = OwnedPart(c, IntentTargetKind.WorkplaceSite, removeOffices[index], workplaceId, $"{c.Payload.Field("removeOffices")}[{index.ToString(CultureInfo.InvariantCulture)}]");
      SetField(c, IntentTargetKind.WorkplaceSite, siteId, "state", "removed");
    }

    c.Label = removeStints.Count > 0 && c.Write.ChangeCount == removeStints.Count ? "Taken off that workplace" : $"{c.EntityField(IntentTargetKind.Workplace, workplaceId, "name")?.GetValue<string>()} changed";
    c.Write.Queue(IntentWriteKind.Homes);
  }

  public static void RemoveWorkplace(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    c.RequireTargetCount(1, "a workplace");
    var workplaceId = c.Entity(IntentTargetKind.Workplace, c.Targets[0], IntentCommandContext.TargetField(0));
    SetField(c, IntentTargetKind.Workplace, workplaceId, "state", "removed");
    c.Label = $"{c.EntityField(IntentTargetKind.Workplace, workplaceId, "name")?.GetValue<string>()} removed";
    c.Write.Queue(IntentWriteKind.Homes);
  }

  public static void AddVenue(IntentCommandContext c)
  {
    c.Payload.AllowOnly("name", "kind", "location", "radius", "address", "town", "country");
    c.RequireTargetCount(0, string.Empty);
    var name = RequiredName(c.Payload, "name");
    var kind = c.Payload.RequiredChoice("kind", VenueKinds);
    var location = c.Payload.RequiredLocation("location");
    var radius = VenueRadius(kind, c.Payload.OptionalNumber("radius", MinRadius, MaxRadius));
    var userPlaceId = c.Write.NewId("user_place");
    CreateUserPlace(c, userPlaceId, name, kind, location, radius, c.Payload.OptionalString("address", 500), c.Payload.OptionalString("town", 200), c.Payload.OptionalString("country", 200));
    c.Write.AddCreated("userPlaceId", userPlaceId);
    c.Label = $"{name} added";
    c.Write.Queue(IntentWriteKind.UserPlaces);
  }

  public static void UpdateVenue(IntentCommandContext c)
  {
    c.Payload.AllowOnly("name", "kind", "location", "radius", "address", "town", "country");
    c.RequireTargetCount(1, "a place people go");
    var id = c.Entity(IntentTargetKind.UserPlace, c.Targets[0], IntentCommandContext.TargetField(0));
    var kind = c.Payload.OptionalChoice("kind", VenueKinds) ?? c.EntityField(IntentTargetKind.UserPlace, id, "kind")!.GetValue<string>();
    if (c.Payload.Has("name"))
    {
      SetField(c, IntentTargetKind.UserPlace, id, "name", RequiredName(c.Payload, "name"));
    }

    if (c.Payload.Has("kind"))
    {
      SetField(c, IntentTargetKind.UserPlace, id, "kind", kind);
    }

    if (c.Payload.OptionalLocation("location") is { } location)
    {
      SetField(c, IntentTargetKind.UserPlace, id, "location", new JsonObject { ["lat"] = location.Lat, ["lon"] = location.Lon });
    }

    if (c.Payload.Has("radius") || c.Payload.Has("kind"))
    {
      var radius = c.Payload.OptionalNumber("radius", MinRadius, MaxRadius) ?? c.EntityField(IntentTargetKind.UserPlace, id, "radius")?.GetValue<double>();
      SetField(c, IntentTargetKind.UserPlace, id, "radius", VenueRadius(kind, radius));
    }

    foreach (var field in new[] { "address", "town", "country" }.Where(c.Payload.Has))
    {
      SetField(c, IntentTargetKind.UserPlace, id, field, c.Payload.OptionalString(field, field == "address" ? 500 : 200) is { Length: > 0 } text ? text : null);
    }

    c.Label = $"{c.EntityField(IntentTargetKind.UserPlace, id, "name")?.GetValue<string>()} changed";
    c.Write.Queue(IntentWriteKind.UserPlaces);
  }

  public static void RemoveVenue(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    c.RequireTargetCount(1, "a place people go");
    var id = c.Entity(IntentTargetKind.UserPlace, c.Targets[0], IntentCommandContext.TargetField(0));
    SetField(c, IntentTargetKind.UserPlace, id, "state", "removed");
    c.Label = $"{c.EntityField(IntentTargetKind.UserPlace, id, "name")?.GetValue<string>()} removed";
    c.Write.Queue(IntentWriteKind.UserPlaces);
  }

  public static void DismissRecurringPlace(IntentCommandContext c)
  {
    c.Payload.AllowOnly("location", "radius");
    c.RequireTargetCount(0, string.Empty);
    var (lat, lon) = c.Payload.RequiredLocation("location");
    var radius = c.Payload.OptionalNumber("radius", 60, 250)
        ?? throw new IntentValidationException(c.Payload.Field("radius"), "radius is required: the place's own radius, 60 to 250 m.");
    var id = c.Write.NewId("recurring_place_dismissal");
    c.Write.Set(IntentKey.Of(IntentTargetKind.RecurringPlaceDismissal, id, "dismissal"), new JsonObject { ["lat"] = lat, ["lon"] = lon, ["radius"] = radius });
    c.Write.AddCreated("dismissalId", id);
    c.Label = "Place set aside";
    c.Write.Queue(IntentWriteKind.Homes);
  }

  /// <summary>Creates a user place: a place people go, an area, or a spot made on the map.</summary>
  public static void CreateUserPlace(IntentCommandContext c, string id, string name, string kind, (double Lat, double Lon) location, double? radius, string? address, string? town, string? country)
  {
    SetField(c, IntentTargetKind.UserPlace, id, "state", "active");
    SetField(c, IntentTargetKind.UserPlace, id, "name", name);
    SetField(c, IntentTargetKind.UserPlace, id, "kind", kind);
    SetField(c, IntentTargetKind.UserPlace, id, "location", new JsonObject { ["lat"] = location.Lat, ["lon"] = location.Lon });
    SetField(c, IntentTargetKind.UserPlace, id, "radius", radius);
    SetField(c, IntentTargetKind.UserPlace, id, "address", string.IsNullOrEmpty(address) ? null : address);
    SetField(c, IntentTargetKind.UserPlace, id, "town", string.IsNullOrEmpty(town) ? null : town);
    SetField(c, IntentTargetKind.UserPlace, id, "country", string.IsNullOrEmpty(country) ? null : country);
    SetField(c, IntentTargetKind.UserPlace, id, "created_from", c.Surface switch
    {
      "what_is_this_place" or "people_page" or "person_page" => "what_is_this_place",
      "tidy_where" or "tidy_sorter" => "tidy_sorter",
      "migration" => "migration",
      _ => "photo_view",
    });
  }

  /// <summary>The distance in metres between two positions on the earth.</summary>
  public static double Metres(double lat1, double lon1, double lat2, double lon2)
  {
    const double EarthRadius = 6_371_000;
    var dLat = double.DegreesToRadians(lat2 - lat1);
    var dLon = double.DegreesToRadians(lon2 - lon1);
    var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
        + Math.Cos(double.DegreesToRadians(lat1)) * Math.Cos(double.DegreesToRadians(lat2)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
    return 2 * EarthRadius * Math.Asin(Math.Min(1, Math.Sqrt(a)));
  }

  /// <summary>
  /// A child's months at a home: from the later of their birth month and the home's start, to
  /// the earlier of the month they turn 18 and the home's end. Null when they were born after the
  /// home ended. Without a birth value, the home's own period.
  /// </summary>
  public static (string? From, string? To)? ChildSpan(string? born, string? homeFrom, string? homeTo)
  {
    if (born is null || !IntentText.TryParseLifeDate(born, out var year, out var date))
    {
      return (homeFrom, homeTo);
    }

    var bornMonth = date is { } full ? IntentText.FormatMonth(full.Year, full.Month) : IntentText.FormatMonth(year, 1);
    var adultMonth = date is { } birthday ? IntentText.FormatMonth(birthday.Year + MaxChildAge, birthday.Month) : IntentText.FormatMonth(year + MaxChildAge, 12);
    var from = homeFrom is null || string.CompareOrdinal(bornMonth, homeFrom) > 0 ? bornMonth : homeFrom;
    var to = homeTo is null || string.CompareOrdinal(adultMonth, homeTo) < 0 ? adultMonth : homeTo;
    return string.CompareOrdinal(from, to) > 0 ? null : (from, to);
  }

  /// <summary>
  /// Making room for a home in between: the person's own home stay before it ends where the new one
  /// starts, and the one after starts where it ends. Periods include their end months, so the
  /// month of a move stays in both. Other residents' stays are never modified.
  /// </summary>
  private static void MakeRoom(IntentCommandContext c, string personId, string homeId, string stayId, string? from, string? to)
  {
    var command = c.Write.Command("""
        SELECT s.id, s.home_id, s.from_month, s.to_month
        FROM home_stays AS s
        INNER JOIN homes AS h ON h.id = s.home_id AND h.state = 'active'
        WHERE s.person_id = $person AND s.state = 'active' AND h.kind = 'home' AND s.id <> $stayId AND s.home_id <> $homeId
        ORDER BY s.from_month IS NOT NULL, s.from_month, s.id;
        """);
    command.Parameters.AddWithValue("$person", personId);
    command.Parameters.AddWithValue("$stayId", stayId);
    command.Parameters.AddWithValue("$homeId", homeId);
    var stays = new List<(string Id, string HomeId, string? From, string? To)>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        stays.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
      }
    }

    var before = from is null ? (int?)null : stays.FindLastIndex(stay => stay.From is null || string.CompareOrdinal(stay.From, from) <= 0);
    var after = stays.FindIndex(stay => stay.From is not null && (from is null || string.CompareOrdinal(stay.From, from) > 0));
    if (before is >= 0 and var b)
    {
      var stay = stays[b];
      if ((stay.From is null || string.CompareOrdinal(from, stay.From) > 0) && (stay.To is null || string.CompareOrdinal(from, stay.To) < 0))
      {
        SetField(c, IntentTargetKind.HomeStay, stay.Id, "to", from, personId);
      }
    }

    if (to is not null && after >= 0)
    {
      var stay = stays[after];
      if ((stay.To is null || string.CompareOrdinal(to, stay.To) < 0) && (stay.From is null || string.CompareOrdinal(to, stay.From) > 0))
      {
        SetField(c, IntentTargetKind.HomeStay, stay.Id, "from", to, personId);
      }
    }
  }

  private static string CreateStay(IntentCommandContext c, string homeId, string personId, string? from, string? to)
  {
    var stayId = c.Write.NewId("home_stay");
    SetField(c, IntentTargetKind.HomeStay, stayId, "state", "active", personId);
    SetField(c, IntentTargetKind.HomeStay, stayId, "home", homeId, personId);
    SetField(c, IntentTargetKind.HomeStay, stayId, "person", personId, personId);
    SetField(c, IntentTargetKind.HomeStay, stayId, "from", from, personId);
    SetField(c, IntentTargetKind.HomeStay, stayId, "to", to, personId);
    return stayId;
  }

  private static List<(string Id, string PersonId, string? From, string? To)> ActiveHomeStays(IntentCommandContext c, string homeId)
  {
    var command = c.Write.Command("SELECT id, person_id, from_month, to_month FROM home_stays WHERE home_id = $homeId AND state = 'active' AND person_id IS NOT NULL ORDER BY created_at, id;");
    command.Parameters.AddWithValue("$homeId", homeId);
    var stays = new List<(string, string, string?, string?)>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      stays.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
    }

    return stays;
  }

  private static void ValidateDisjointStaysAtHome(IntentCommandContext c, string homeId, string field)
  {
    var byPerson = ActiveHomeStays(c, homeId)
        .GroupBy(stay => stay.PersonId, StringComparer.Ordinal);
    foreach (var group in byPerson)
    {
      var list = group
          .Select(stay => (
              Start: People.MonthNumber.Parse(People.MonthNumber.Start(stay.From)),
              End: People.MonthNumber.Parse(People.MonthNumber.End(stay.To))))
          .OrderBy(item => item.Start ?? int.MinValue)
          .ThenBy(item => item.End ?? int.MaxValue)
          .ToList();
      for (var i = 1; i < list.Count; i++)
      {
        var prev = list[i - 1];
        var next = list[i];
        if (prev.End is null || next.Start is null || next.Start <= prev.End)
        {
          throw new IntentValidationException(field, "Stays for the same person at the same place cannot overlap.");
        }
      }
    }
  }

  private static string OwnedHomeStay(IntentCommandContext c, string id, string homeId, string field)
  {
    c.Entity(IntentTargetKind.HomeStay, id, field);
    return c.EntityField(IntentTargetKind.HomeStay, id, "home")?.GetValue<string>() == homeId
        ? id
        : throw new IntentValidationException(field, $"'{id}' is not part of this place.");
  }

  private static void ValidateLifespan(
      IntentCommandContext c,
      string personId,
      string? from,
      string? to,
      IntentPayload payload,
      bool requireEndWhenDied,
      bool checkFrom,
      bool checkTo)
  {
    var born = c.EntityField(IntentTargetKind.Person, personId, "born")?.GetValue<string>();
    if (born is not null && IntentText.TryParseLifeDate(born, out var bornYear, out _))
    {
      var bornStart = IntentText.FormatMonth(bornYear, 1);
      if (checkFrom && from is not null && string.CompareOrdinal(People.MonthNumber.Start(from), bornStart) < 0)
      {
        throw new IntentValidationException(payload.Field("from"), "A period cannot start before the person was born.");
      }

      if (checkTo && to is not null && string.CompareOrdinal(People.MonthNumber.End(to), bornStart) < 0)
      {
        throw new IntentValidationException(payload.Field("to"), "A period cannot end before the person was born.");
      }
    }

    var died = c.EntityField(IntentTargetKind.Person, personId, "died")?.GetValue<string>();
    if (died is not null && IntentText.TryParseLifeDate(died, out var diedYear, out var diedDate))
    {
      var diedEnd = diedDate is { } d ? IntentText.FormatMonth(d.Year, d.Month) : IntentText.FormatMonth(diedYear, 12);
      if (requireEndWhenDied && to is null)
      {
        throw new IntentValidationException(payload.Field("to"), "Choose an end date for someone who has died.");
      }

      if (checkFrom && from is not null && string.CompareOrdinal(People.MonthNumber.Start(from), diedEnd) > 0)
      {
        throw new IntentValidationException(payload.Field("from"), "A period cannot start after the person died.");
      }

      if (checkTo && to is not null && string.CompareOrdinal(People.MonthNumber.End(to), diedEnd) > 0)
      {
        throw new IntentValidationException(payload.Field("to"), "A period cannot end after the person died.");
      }
    }
  }

  private static void AddOffices(IntentCommandContext c, string workplaceId)
  {
    var sites = Sites(c, workplaceId);
    foreach (var office in c.Payload.OptionalObjects("offices") ?? Array.Empty<IntentPayload>())
    {
      office.AllowOnly("location", "radius", "label", "kind");
      var location = office.RequiredLocation("location");
      var radius = Math.Max(MinOfficeRadius, office.OptionalNumber("radius", MinRadius, MaxRadius) ?? DefaultOfficeRadius);
      var label = office.OptionalString("label", 200);
      var kind = office.OptionalChoice("kind", SiteKinds) ?? "office";
      if (sites.Any(site => Metres(site.Lat, site.Lon, location.Lat, location.Lon) < OfficeSpacingMetres))
      {
        continue;
      }

      var siteId = c.Write.NewId("workplace_site");
      SetField(c, IntentTargetKind.WorkplaceSite, siteId, "state", "active");
      SetField(c, IntentTargetKind.WorkplaceSite, siteId, "workplace", workplaceId);
      SetField(c, IntentTargetKind.WorkplaceSite, siteId, "location", new JsonObject { ["lat"] = location.Lat, ["lon"] = location.Lon });
      SetField(c, IntentTargetKind.WorkplaceSite, siteId, "radius", radius);
      SetField(c, IntentTargetKind.WorkplaceSite, siteId, "label", string.IsNullOrEmpty(label) ? null : label);
      SetField(c, IntentTargetKind.WorkplaceSite, siteId, "kind", kind);
      sites.Add((location.Lat, location.Lon));
    }
  }

  /// <summary>
  /// Stints for people: a stint that overlaps a stint the person already has at this workplace
  /// widens the first such stint; one that does not overlap is added on its own. Returns the
  /// number of people.
  /// </summary>
  private static int AddStints(IntentCommandContext c, string workplaceId)
  {
    var people = c.Payload.OptionalObjects("people") ?? Array.Empty<IntentPayload>();
    foreach (var person in people)
    {
      person.AllowOnly("personId", "from", "to");
      var personId = c.HumanPerson(person.RequiredString("personId"), person.Field("personId"), NoPetPlace);
      var (from, to) = Period(person, null, null);
      ValidateLifespan(c, personId, from, to, person, requireEndWhenDied: true, checkFrom: true, checkTo: true);
      var existing = Stints(c, workplaceId, personId).FirstOrDefault(stint => Overlaps(stint.From, stint.To, from, to));
      if (existing.Id is null)
      {
        var stintId = c.Write.NewId("workplace_stint");
        SetField(c, IntentTargetKind.WorkplaceStint, stintId, "state", "active", personId);
        SetField(c, IntentTargetKind.WorkplaceStint, stintId, "workplace", workplaceId, personId);
        SetField(c, IntentTargetKind.WorkplaceStint, stintId, "person", personId, personId);
        SetField(c, IntentTargetKind.WorkplaceStint, stintId, "from", from, personId);
        SetField(c, IntentTargetKind.WorkplaceStint, stintId, "to", to, personId);
        continue;
      }

      // An open start means "not known", so a start that is set replaces it; an open end stays open unless the person has died.
      var died = c.EntityField(IntentTargetKind.Person, personId, "died")?.GetValue<string>();
      var diedEnd = died is not null && IntentText.TryParseLifeDate(died, out var diedYear, out var diedDate)
          ? (diedDate is { } d ? IntentText.FormatMonth(d.Year, d.Month) : IntentText.FormatMonth(diedYear, 12))
          : null;
      var widenedFrom = new[] { existing.From, from }.Where(value => value is not null).Min(StringComparer.Ordinal);
      string? widenedTo;
      if (diedEnd is not null)
      {
        var existingCapped = existing.To is null || string.CompareOrdinal(existing.To, diedEnd) > 0 ? diedEnd : existing.To;
        widenedTo = string.CompareOrdinal(existingCapped, to!) >= 0 ? existingCapped : to;
      }
      else
      {
        widenedTo = existing.To is null || to is null ? null : string.CompareOrdinal(existing.To, to) >= 0 ? existing.To : to;
      }

      SetField(c, IntentTargetKind.WorkplaceStint, existing.Id, "from", widenedFrom, personId);
      SetField(c, IntentTargetKind.WorkplaceStint, existing.Id, "to", widenedTo, personId);
    }

    return people.Count;
  }

  /// <summary>Two periods overlap unless one ends before the other starts; an open side overlaps everything on that side.</summary>
  public static bool Overlaps(string? fromA, string? toA, string? fromB, string? toB) =>
      (toA is null || fromB is null || string.CompareOrdinal(toA, fromB) >= 0)
      && (toB is null || fromA is null || string.CompareOrdinal(fromA, toB) <= 0);

  private static List<(double Lat, double Lon)> Sites(IntentCommandContext c, string workplaceId)
  {
    var command = c.Write.Command("SELECT latitude, longitude FROM workplace_sites WHERE workplace_id = $id AND state = 'active' AND latitude IS NOT NULL ORDER BY id;");
    command.Parameters.AddWithValue("$id", workplaceId);
    var sites = new List<(double, double)>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      sites.Add((reader.GetDouble(0), reader.GetDouble(1)));
    }

    return sites;
  }

  private static List<(string? Id, string? From, string? To)> Stints(IntentCommandContext c, string workplaceId, string personId)
  {
    var command = c.Write.Command("SELECT id, from_month, to_month FROM workplace_stints WHERE workplace_id = $workplace AND person_id = $person AND state = 'active' ORDER BY created_at, id;");
    command.Parameters.AddWithValue("$workplace", workplaceId);
    command.Parameters.AddWithValue("$person", personId);
    var stints = new List<(string?, string?, string?)>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      stints.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
    }

    return stints;
  }

  /// <summary>An active stint or site of this workplace.</summary>
  private static string OwnedPart(IntentCommandContext c, string targetKind, string id, string workplaceId, string field)
  {
    c.Entity(targetKind, id, field);
    return c.EntityField(targetKind, id, "workplace")?.GetValue<string>() == workplaceId
        ? id
        : throw new IntentValidationException(field, $"'{id}' is not part of this workplace.");
  }

  /// <summary>
  /// A period of months, <c>from</c> and <c>to</c> as YYYY-MM or, when only the year is known, YYYY; either open (null).
  /// A year alone is kept as the months it stands for: a start in January, an end in December. Absent fields keep the
  /// current value.
  /// </summary>
  private static (string? From, string? To) Period(IntentPayload payload, string? currentFrom, string? currentTo)
  {
    var from = payload.Has("from") ? People.MonthNumber.Start(Month(payload, "from")) : currentFrom;
    var to = payload.Has("to") ? People.MonthNumber.End(Month(payload, "to")) : currentTo;
    if (from is not null && to is not null && string.CompareOrdinal(People.MonthNumber.Start(from), People.MonthNumber.End(to)) > 0)
    {
      throw new IntentValidationException(payload.Field("to"), "A period cannot end before it starts.");
    }

    return (from, to);
  }

  private static string? Month(IntentPayload payload, string name)
  {
    var text = payload.OptionalString(name);
    if (string.IsNullOrEmpty(text))
    {
      return null;
    }

    var year = text.Length == 4 && int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var whole) ? whole : 0;
    return year is >= 1800 and <= 9999 || (IntentText.TryParseMonth(text, out var month) && month.Year is >= 1800 and <= 9999)
        ? text
        : throw new IntentValidationException(payload.Field(name), $"{name} must be a month, YYYY-MM, or a year, YYYY.");
  }

  private static double VenueRadius(string kind, double? radius) =>
      kind == "area" ? radius ?? DefaultAreaRadius : Math.Min(radius ?? DefaultVenueRadius, MaxVenueRadius);

  private static string RequiredName(IntentPayload payload, string name)
  {
    var text = payload.RequiredString(name, 200);
    return text.Length > 0 ? text : throw new IntentValidationException(payload.Field(name), $"{name} must not be empty.");
  }

  private static string KindWord(string kind) => kind switch
  {
    "home" => "Home",
    "cabin" => "Cabin",
    "work" => "Work place",
    "school" => "School",
    _ => "Place",
  };

  private static void SetField(IntentCommandContext c, string targetKind, string id, string field, JsonNode? value, string? personId = null) =>
      c.Write.Set(IntentKey.Of(targetKind, id, field), value, personId: personId);
}
