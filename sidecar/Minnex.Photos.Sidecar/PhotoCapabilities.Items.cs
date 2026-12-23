// Item curation, copies, derivatives, user places, Tidy, and undo/redo capabilities across `read` and `organize`.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

internal sealed partial class PhotoCapabilities
{
  private IEnumerable<PhotoCapability> ItemReads()
  {
    yield return Read(
        "photos.copies.list",
        "List file copies, stack, look-alikes, and derivatives of a photo",
        "Inspect all file copies of a photo, its stack members at a chosen stack slider level, visually similar look-alikes, non-destructive edited derivatives, and Studio jobs.",
        WithPagingFields(new JsonObject
        {
          ["id"] = String("Photo id (minnex_item_...)."),
          ["level"] = EnumSchema("Stack slider level for stack membership (default bursts).", "photos", "bursts", "moments", "lookAlikes", "scenes"),
        }),
        new[] { "id" },
        CopiesListAsync,
        ItemsTag,
        PagedSchema(GenericRecordSchema(), extraProperties: new JsonObject
        {
          ["id"] = ScalarSchema("string"),
          ["stack"] = new JsonObject { ["type"] = new JsonArray("object", "null") },
          ["similar"] = new JsonObject { ["type"] = new JsonArray("object", "null") },
          ["derivatives"] = ArrayOf(GenericRecordSchema()),
          ["studioJobs"] = ArrayOf(GenericRecordSchema()),
        }));

    yield return Read(
        "photos.histories.list",
        "List change history for a photo, person, or settings",
        "List the chronological user-intent change history (and current user intent overrides for a photo) for an item, a person, or library settings.",
        WithPagingFields(new JsonObject
        {
          ["targetKind"] = EnumSchema("Which record's history to read (default item).", "item", "person", "settings"),
          ["targetId"] = String("Photo id (minnex_item_...) when targetKind is item, or person id when targetKind is person."),
        }),
        Array.Empty<string>(),
        HistoriesListAsync,
        ItemsTag,
        PagedSchema(GenericRecordSchema(), withTotal: true, extraProperties: new JsonObject
        {
          ["intent"] = new JsonObject { ["type"] = new JsonArray("object", "null") },
        }));

    yield return Read(
        "photos.changes.list",
        "List intent change sets",
        "List user-intent change sets from the change feed (forward from cursor or backward from newest), or inspect derivations queued for a specific changeSetId.",
        WithPagingFields(new JsonObject
        {
          ["direction"] = EnumSchema("Feed direction: newest reads backward from most recent; oldest reads forward from cursor (default newest).", "newest", "oldest"),
          ["changeSetIds"] = StringArraySchema("A change set id.", "Optional explicit change set ids to fetch."),
          ["changeSetId"] = String("Optional single change set id to include derivation execution status."),
        }),
        Array.Empty<string>(),
        ChangesListAsync,
        ItemsTag,
        PagedSchema(GenericRecordSchema(), extraProperties: new JsonObject
        {
          ["derivations"] = new JsonObject { ["type"] = new JsonArray("object", "null") },
        }));

    yield return Read(
        "photos.tidy.get",
        "Get Tidy rooms, scans, and suggestions",
        "List photos needing dates or places, excluded clutter photos, or scanned photo sessions in Tidy, plus optional time hints, scan suggestions, or moment place plans.",
        WithPagingFields(new JsonObject
        {
          ["room"] = EnumSchema("Tidy room to inspect (default place).", "place", "time", "out", "scans"),
          ["show"] = EnumSchema("Filter state within the room (open or later for place/time/out; waiting, undated, dated, or all for scans).", "open", "later", "waiting", "undated", "dated", "all"),
          ["order"] = EnumSchema("Sort order for place/time/out rooms.", "newest", "oldest", "easiest"),
          ["from"] = EnumSchema("Source filter (camera keeps camera photos only; all includes every photo).", "all", "camera"),
          ["day"] = Day("Optional day YYYY-MM-DD to include timeHints."),
          ["session"] = String("Optional scan session id to include scanHints."),
          ["momentKey"] = String("Optional moment key to include placePlan."),
          ["minnexItemIds"] = StringArraySchema("A photo id (minnex_item_...).", "Optional photo ids to inspect placePlan and captureTimes (up to 2,000).", maxItems: 2_000),
        }),
        Array.Empty<string>(),
        TidyGetAsync,
        ItemsTag,
        PagedSchema(GenericRecordSchema(), extraProperties: new JsonObject
        {
          ["room"] = ScalarSchema("string"),
          ["raw"] = new JsonObject { ["type"] = new JsonArray("object", "null") },
          ["hints"] = new JsonObject { ["type"] = new JsonArray("object", "null") },
        }));
  }

  private IEnumerable<PhotoCapability> ItemWrites()
  {
    yield return Write(
        "photos.items.retime",
        "Update photo capture times or dates",
        "Set exact capture time, shift capture times by minutes, set date-only or rough date (month, season, year, range, or by person's age), keep date only, reject look-alike copy time, or clear user time overrides.",
        new JsonObject
        {
          ["minnexItemIds"] = StringArraySchema("A photo id (minnex_item_...).", "Target photo ids.", minItems: 1),
          ["action"] = EnumSchema("Time operation (default setCaptureTime).", "setCaptureTime", "setCaptureDate", "setRoughDate", "keepDateOnly", "rejectCopyTime", "clearCaptureTime"),
          ["at"] = String("Local capture timestamp YYYY-MM-DDTHH:mm:ss when action is setCaptureTime."),
          ["shiftMinutes"] = NumberSchema("Minutes to shift existing capture times when action is setCaptureTime."),
          ["from"] = String("Optional source fileCopyId or look-alike minnexItemId when action is setCaptureTime."),
          ["why"] = EnumSchema("Reason code (hand or like for setCaptureTime; hand or age for setRoughDate).", "hand", "like", "age"),
          ["date"] = Day("Capture date YYYY-MM-DD when action is setCaptureDate."),
          ["precision"] = EnumSchema("Rough date precision when action is setRoughDate.", "month", "season", "year", "range", "about"),
          ["year"] = Integer("Year for rough date.", IntentItemCommands.FirstRoughYear, 2200),
          ["month"] = Integer("Month 1 to 12 when precision is month.", 1, 12),
          ["season"] = EnumSchema("Season when precision is season.", "winter", "spring", "summer", "autumn"),
          ["fromYear"] = Integer("Range start year when precision is range.", IntentItemCommands.FirstRoughYear, 2200),
          ["toYear"] = Integer("Range end year when precision is range.", IntentItemCommands.FirstRoughYear, 2200),
          ["age"] = new JsonObject { ["type"] = "object", ["description"] = "Person age { personId, months } when action is setRoughDate and why is age." },
          ["hint"] = EnumSchema("Optional rough date source hint.", "own_answers", "face_ages", "similar_photos", "folder_name"),
        },
        new[] { "minnexItemIds" },
        ItemsRetimeAsync,
        PhotoPermissionGroup.Organize,
        ItemsTag);

    yield return Write(
        "photos.items.place",
        "Place photos on the map or along a workout route",
        "Set or clear photo GPS coordinates and place names, reject an inferred place, or position/exclude/restore photos along a workout route.",
        new JsonObject
        {
          ["action"] = EnumSchema("Place or route operation (default setPlace).", "setPlace", "clearPlace", "rejectInferredPlace", "setRoutePosition", "keepRoutePosition", "leaveOutOfActivity", "restoreActivityItems"),
          ["minnexItemIds"] = StringArraySchema("A photo id (minnex_item_...).", "Target photo ids (required except for restoreActivityItems)."),
          ["location"] = LocationSchema("Coordinates { lat, lon } when action is setPlace or setRoutePosition."),
          ["placeId"] = String("Optional gazetteer place id when action is setPlace."),
          ["userPlaceId"] = String("Optional saved user place id when action is setPlace."),
          ["name"] = String("Optional new spot name to create and assign when action is setPlace."),
          ["address"] = new JsonObject { ["type"] = "string", ["maxLength"] = 500, ["description"] = "Optional street address." },
          ["town"] = String("Optional town name when creating a new spot."),
          ["country"] = String("Optional country name when creating a new spot."),
          ["why"] = String("Optional placement reason (such as hand, map, search, or time)."),
          ["evidence"] = StringArraySchema("A photo id (minnex_item_...).", "Optional supporting photo ids.", maxItems: 40),
          ["fromFileCopyId"] = String("Optional file copy id whose GPS coordinates should place the photo."),
          ["activityId"] = String("Workout/activity id for route operations."),
          ["routeSeconds"] = NumberSchema("Seconds from workout start when action is setRoutePosition.", -86_400, 7 * 86_400),
          ["km"] = NumberSchema("Optional distance along route in kilometres.", 0, 100_000),
          ["elevation"] = NumberSchema("Optional elevation in metres.", -1_000, 10_000),
        },
        Array.Empty<string>(),
        ItemsPlaceAsync,
        PhotoPermissionGroup.Organize,
        ItemsTag);

    yield return Write(
        "photos.items.describe",
        "Set titles, captions, or keywords on photos",
        "Set or clear a photo's title or caption, add or remove user keywords, take away an AI tag, or restore removed AI tags.",
        new JsonObject
        {
          ["minnexItemIds"] = StringArraySchema("A photo id (minnex_item_...).", "Target photo ids.", minItems: 1),
          ["action"] = EnumSchema("Metadata operation to perform.", "setTitle", "setCaption", "addKeyword", "removeKeyword", "rejectAiKeyword", "restoreAiKeywords"),
          ["text"] = new JsonObject { ["type"] = new JsonArray("string", "null"), ["maxLength"] = 5_000, ["description"] = "Title or caption text (null or empty clears it) for setTitle or setCaption." },
          ["word"] = String("Keyword text for addKeyword or removeKeyword."),
          ["label"] = String("AI tag label to reject when action is rejectAiKeyword."),
        },
        new[] { "minnexItemIds", "action" },
        ItemsDescribeAsync,
        PhotoPermissionGroup.Organize,
        ItemsTag);

    yield return Write(
        "photos.items.turn",
        "Rotate photos left or right",
        "Turn one or more photos 90 degrees clockwise (quarterTurns: 1) or counter-clockwise (quarterTurns: -1).",
        new JsonObject
        {
          ["minnexItemIds"] = StringArraySchema("A photo id (minnex_item_...).", "Target photo ids.", minItems: 1),
          ["quarterTurns"] = Integer("1 to turn right (90 degrees clockwise) or -1 to turn left (90 degrees counter-clockwise).", -1, 1),
        },
        new[] { "minnexItemIds", "quarterTurns" },
        ItemsTurnAsync,
        PhotoPermissionGroup.Organize,
        ItemsTag);

    yield return Write(
        "photos.items.favorite",
        "Mark or unmark favorite photos",
        "Mark one or more photos as favorites (favorite: true) or remove them from favorites (favorite: false).",
        new JsonObject
        {
          ["minnexItemIds"] = StringArraySchema("A photo id (minnex_item_...).", "Target photo ids.", minItems: 1),
          ["favorite"] = ScalarSchema("boolean", "True to mark as favorite; false to unfavorite."),
        },
        new[] { "minnexItemIds", "favorite" },
        ItemsFavoriteAsync,
        PhotoPermissionGroup.Organize,
        ItemsTag,
        idempotent: true);

    yield return Write(
        "photos.items.sensitivity",
        "Override or reset photo sensitivity",
        "Mark one or more photos sensitive or not sensitive, or clear the manual override so the sensitivity detector decides again.",
        new JsonObject
        {
          ["minnexItemIds"] = StringArraySchema("A photo id (minnex_item_...).", "Target photo ids.", minItems: 1),
          ["action"] = EnumSchema("setSensitivity sets a manual override; clearSensitivity restores classifier control.", "setSensitivity", "clearSensitivity"),
          ["state"] = EnumSchema("Sensitivity state when action is setSensitivity.", "sensitive", "not"),
        },
        new[] { "minnexItemIds", "action" },
        ItemsSensitivityAsync,
        PhotoPermissionGroup.Organize,
        ItemsTag,
        idempotent: true);

    yield return Write(
        "photos.items.clutter",
        "Manage library exclusions, Tidy deferrals, collage markers, and scan markers",
        "Exclude photos from the library (leaveOut) or bring them back (keepIn), defer or resume Tidy items (leaveForNow, takeUpAgain), mark/unmark collages, or mark/unmark scans.",
        new JsonObject
        {
          ["minnexItemIds"] = StringArraySchema("A photo id (minnex_item_...).", "Target photo ids.", minItems: 1),
          ["action"] = EnumSchema("Clutter or Tidy operation.", "leaveOut", "keepIn", "leaveForNow", "takeUpAgain", "markCollage", "unmarkCollage", "markNotCollage", "markScan", "unmarkScan", "markNotScan"),
          ["room"] = EnumSchema("Tidy room when action is leaveForNow or takeUpAgain.", "place", "time"),
        },
        new[] { "minnexItemIds", "action" },
        ItemsClutterAsync,
        PhotoPermissionGroup.Organize,
        ItemsTag,
        idempotent: true);

    yield return Write(
        "photos.copies.update",
        "Manage file copies and stack covers",
        "Choose which file copy represents a photo, set copies aside, mark copies as edits, split or join file copies across items, merge duplicate items, or set/clear a stack cover.",
        new JsonObject
        {
          ["action"] = EnumSchema("Copy or stack operation.", "showFileCopy", "setFileCopyAside", "markFileCopyEdit", "splitFileCopy", "joinFileCopy", "addCopies", "chooseStackCover", "clearStackCover"),
          ["minnexItemId"] = String("Target photo id for showFileCopy, splitFileCopy, joinFileCopy, addCopies, or chooseStackCover."),
          ["fileCopyId"] = String("File copy id for showFileCopy, splitFileCopy, or joinFileCopy."),
          ["fileCopyIds"] = StringArraySchema("A file copy id.", "File copy ids for setFileCopyAside or markFileCopyEdit.", minItems: 1),
          ["minnexItemIds"] = StringArraySchema("A photo id (minnex_item_...).", "Duplicate photo ids to merge into minnexItemId when action is addCopies.", minItems: 1),
          ["aside"] = ScalarSchema("boolean", "Whether the copies are set aside when action is setFileCopyAside."),
          ["edit"] = ScalarSchema("boolean", "Whether the copies are marked as edits when action is markFileCopyEdit."),
          ["level"] = EnumSchema("Stack slider level when action is chooseStackCover.", "bursts", "moments", "lookAlikes", "scenes"),
          ["stackId"] = String("Stack id when action is clearStackCover."),
        },
        new[] { "action" },
        CopiesUpdateAsync,
        PhotoPermissionGroup.Organize,
        ItemsTag);

    yield return Write(
        "photos.places.save",
        "Save homes, workplaces, and user places",
        "Add, update, or remove a person's home, a workplace (with office sites and stints), or a named venue/area people visit, or dismiss a recurring place suggestion.",
        new JsonObject
        {
          ["action"] = EnumSchema("Saved-place command.", "homes.add", "homes.update", "homes.remove", "homes.rejectMember", "workplaces.add", "workplaces.update", "workplaces.remove", "venues.add", "venues.update", "venues.remove", "places.dismissSuggestion"),
          ["targetId"] = String("Optional primary personId for homes.add; homeId for homes.update/remove/rejectMember; workplaceId for workplaces.update/remove; userPlaceId for venues.update/remove."),
          ["secondTargetId"] = String("Rejected member personId when action is homes.rejectMember."),
          ["homeId"] = String("Existing homeId to reuse when action is homes.add."),
          ["name"] = String("Workplace or venue name."),
          ["label"] = NullableStringSchema("Optional home label.", 200),
          ["kind"] = String("Home kind (home, cabin, work, school, other) or venue kind (bar, restaurant, cafe, shop, sport, culture, hotel, airport, other, area)."),
          ["type"] = EnumSchema("Workplace type.", "employer", "client", "own", "school"),
          ["location"] = LocationSchema("Coordinates { lat, lon }."),
          ["radius"] = NumberSchema("Radius in metres (20 to 2000).", 20, 2_000),
          ["from"] = NullableStringSchema("Start month YYYY-MM or year YYYY for a stay.", 16),
          ["to"] = NullableStringSchema("End month YYYY-MM or year YYYY for a stay.", 16),
          ["stays"] = new JsonObject { ["type"] = "array", ["items"] = GenericRecordSchema(), ["description"] = "Home stays to add [{ personId, from?, to? }] on homes.add, or existing stays to update [{ stayId, from?, to? }] on homes.update." },
          ["addStays"] = new JsonObject { ["type"] = "array", ["items"] = GenericRecordSchema(), ["description"] = "Additional home stays to add [{ personId, from?, to? }] on homes.update." },
          ["removeStays"] = StringArraySchema("A home stay id.", "Home stay ids to remove on homes.update."),
          ["makeRoom"] = ScalarSchema("boolean", "Whether to trim adjacent home stays for the primary person when saving a home."),
          ["offices"] = new JsonObject { ["type"] = "array", ["items"] = GenericRecordSchema(), ["description"] = "Workplace office sites [{ location, radius?, label?, kind? }]." },
          ["people"] = new JsonObject { ["type"] = "array", ["items"] = GenericRecordSchema(), ["description"] = "Workplace stints to add [{ personId, from?, to? }]." },
          ["stints"] = new JsonObject { ["type"] = "array", ["items"] = GenericRecordSchema(), ["description"] = "Existing stints to update [{ stintId, from?, to? }]." },
          ["removeStints"] = StringArraySchema("A workplace stint id.", "Workplace stint ids to remove."),
          ["removeOffices"] = StringArraySchema("A workplace site id.", "Workplace office site ids to remove."),
          ["address"] = NullableStringSchema("Street address for a venue.", 500),
          ["town"] = NullableStringSchema("Town for a venue.", 200),
          ["country"] = NullableStringSchema("Country for a venue.", 200),
        },
        new[] { "action" },
        PlacesSaveAsync,
        PhotoPermissionGroup.Organize,
        PlacesAndTripsTag);

    yield return Write(
        "photos.derivatives.manage",
        "Create, delete, or manage non-destructive photo edits and Studio versions",
        "Render and save a non-destructive crop/rotate/exposure derivative recipe, delete an edited version, or start/keep/cancel/discard a Minnex Studio job.",
        new JsonObject
        {
          ["action"] = EnumSchema("Derivative or Studio operation.", "create", "delete", "keepStudio", "studioStart", "studioCancel", "studioKeep", "studioDiscard"),
          ["minnexItemId"] = String("Photo id (minnex_item_...) for create, keepStudio, or studioStart."),
          ["derivativeId"] = String("Derivative id for delete."),
          ["recipe"] = new JsonObject { ["type"] = "object", ["description"] = "Non-destructive edit recipe object when action is create." },
          ["replaces"] = String("Optional existing derivative id replaced by create."),
          ["from"] = String("Optional base derivative id to edit from."),
          ["jobId"] = String("Studio job id for keepStudio, studioCancel, studioKeep, or studioDiscard."),
          ["tool"] = EnumSchema("Studio tool id when action is studioStart.", Studio.StudioTools.All.ToArray()),
          ["params"] = new JsonObject { ["type"] = "object", ["description"] = "Tool parameters when action is studioStart." },
          ["quality"] = EnumSchema("Studio render quality when action is studioStart.", Studio.StudioTools.PreviewQuality, Studio.StudioTools.FinalQuality),
        },
        new[] { "action" },
        DerivativesManageAsync,
        PhotoPermissionGroup.Organize,
        ItemsTag);

    yield return Write(
        "photos.changes.undo",
        "Undo a user-intent change set, group, session, or log entry",
        "Revert a change set (by changeSetId), an undo group (by group), the newest group in a session (by session), a single change log entry (by logId), or a field on target items.",
        new JsonObject
        {
          ["changeSetId"] = String("Change set id to undo."),
          ["group"] = String("Undo group id to revert."),
          ["session"] = String("Session id whose latest undoable group should be reverted."),
          ["logId"] = String("Single intent log entry id to revert."),
          ["field"] = String("Field name to revert on minnexItemIds."),
          ["minnexItemIds"] = StringArraySchema("A photo id (minnex_item_...).", "Target photo ids when reverting by field."),
        },
        Array.Empty<string>(),
        ChangesUndoAsync,
        PhotoPermissionGroup.Organize,
        ItemsTag);

    yield return Write(
        "photos.changes.redo",
        "Redo a reverted change set or put back a single change",
        "Re-apply a previously undone change set or group (by passing the revert changeSetId or group), or put back a single log entry or item field.",
        new JsonObject
        {
          ["changeSetId"] = String("Revert change set id to redo."),
          ["group"] = String("Revert group id to redo."),
          ["logId"] = String("Intent log entry id to put back."),
          ["field"] = String("Field name to put back on minnexItemIds."),
          ["minnexItemIds"] = StringArraySchema("A photo id (minnex_item_...).", "Target photo ids when putting back by field."),
        },
        Array.Empty<string>(),
        ChangesRedoAsync,
        PhotoPermissionGroup.Organize,
        ItemsTag);
  }

  private async Task<JsonObject> CopiesListAsync(JsonObject arguments, CancellationToken token)
  {
    var id = Required(arguments, "id");
    var level = Optional(arguments, "level") ?? "bursts";
    var escaped = Uri.EscapeDataString(id);
    var copiesView = await GetAsync($"/api/app/minnex-items/{escaped}/file-copies", token).ConfigureAwait(false);
    var similarView = await GetAsync($"/api/app/minnex-items/{escaped}/similar", token).ConfigureAwait(false);
    var stackView = await GetAsync($"/api/app/minnex-items/{escaped}/stack?level={Uri.EscapeDataString(level)}", token).ConfigureAwait(false);
    var derivView = await GetAsync($"/api/app/photos/{escaped}/derivatives", token).ConfigureAwait(false);
    JsonArray studioJobs = new();
    try
    {
      var studio = await GetAsync($"/api/app/photos/{escaped}/studio/jobs", token).ConfigureAwait(false);
      studioJobs = (studio["jobs"] as JsonArray)?.DeepClone() as JsonArray ?? new JsonArray();
    }
    catch (CapabilityProblem problem) when (problem.Code == "not_found")
    {
    }

    var allCopies = (copiesView["fileCopies"] as JsonArray ?? copiesView["copies"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
    var offset = Offset(arguments);
    var limit = Limit(arguments);
    var slice = allCopies.Skip(offset).Take(limit).Select(c => c.DeepClone()).ToArray();
    return Content(new JsonObject
    {
      ["id"] = id,
      ["items"] = new JsonArray(slice),
      ["next"] = NextCursor(offset + slice.Length, allCopies.Count),
      ["stack"] = stackView.DeepClone(),
      ["similar"] = similarView.DeepClone(),
      ["derivatives"] = (derivView["derivatives"] as JsonArray ?? derivView["versions"] as JsonArray ?? new JsonArray()).DeepClone(),
      ["studioJobs"] = studioJobs,
    });
  }

  private async Task<JsonObject> HistoriesListAsync(JsonObject arguments, CancellationToken token)
  {
    var targetKind = Optional(arguments, "targetKind") ?? "item";
    var offset = Offset(arguments);
    var limit = Limit(arguments);
    string route;
    JsonNode? intentSnapshot = null;
    switch (targetKind)
    {
      case "item":
      {
        var id = Optional(arguments, "targetId") ?? throw new CapabilityProblem("targetId is required when targetKind is item.", field: "targetId");
        var escaped = Uri.EscapeDataString(id);
        route = $"/api/app/minnex-items/{escaped}/history?offset={offset.ToString(CultureInfo.InvariantCulture)}&limit={limit.ToString(CultureInfo.InvariantCulture)}";
        intentSnapshot = await GetAsync($"/api/app/minnex-items/{escaped}/intent", token).ConfigureAwait(false);
        break;
      }
      case "person":
      {
        var rawPerson = Optional(arguments, "targetId") ?? throw new CapabilityProblem("targetId is required when targetKind is person.", field: "targetId");
        var personId = await ResolvePersonIdAsync(rawPerson, "targetId", token).ConfigureAwait(false);
        route = $"/api/app/people/{Uri.EscapeDataString(personId)}/history?offset={offset.ToString(CultureInfo.InvariantCulture)}&limit={limit.ToString(CultureInfo.InvariantCulture)}";
        break;
      }
      case "settings":
        route = $"/api/app/settings/history?offset={offset.ToString(CultureInfo.InvariantCulture)}&limit={limit.ToString(CultureInfo.InvariantCulture)}";
        break;
      default:
        throw new CapabilityProblem($"Unknown targetKind '{targetKind}'.", field: "targetKind");
    }

    var page = await GetAsync(route, token).ConfigureAwait(false);
    var entries = page["entries"] as JsonArray ?? new JsonArray();
    var total = page["total"]?.GetValue<int>() ?? entries.Count;
    return Content(new JsonObject
    {
      ["total"] = total,
      ["items"] = entries.DeepClone(),
      ["next"] = NextCursor(offset + entries.Count, total),
      ["intent"] = intentSnapshot?.DeepClone(),
    });
  }

  private async Task<JsonObject> ChangesListAsync(JsonObject arguments, CancellationToken token)
  {
    var limit = Limit(arguments);
    JsonNode? derivations = null;
    if (Optional(arguments, "changeSetId") is { } singleSetId)
    {
      derivations = await GetAsync($"/api/app/intent/changes/{Uri.EscapeDataString(singleSetId)}/derivations", token).ConfigureAwait(false);
    }

    if (OptionalStrings(arguments, "changeSetIds", maxItems: 200) is { Count: > 0 } ids)
    {
      var byIds = await GetAsync($"/api/app/intent/changes?ids={Uri.EscapeDataString(string.Join(',', ids))}", token).ConfigureAwait(false);
      var sets = byIds["changeSets"] as JsonArray ?? byIds["items"] as JsonArray ?? new JsonArray();
      return Content(new JsonObject
      {
        ["items"] = sets.DeepClone(),
        ["next"] = null,
        ["derivations"] = derivations?.DeepClone(),
      });
    }

    var direction = Optional(arguments, "direction") ?? "newest";
    long cursorNumber = 0;
    if (Optional(arguments, "cursor") is { } rawCursor)
    {
      if (!long.TryParse(rawCursor, NumberStyles.None, CultureInfo.InvariantCulture, out cursorNumber) || cursorNumber < 0)
      {
        throw new CapabilityProblem("cursor must be a non-negative integer cursor.", field: "cursor");
      }
    }

    var queryParam = direction == "oldest"
        ? $"after={cursorNumber.ToString(CultureInfo.InvariantCulture)}"
        : $"before={cursorNumber.ToString(CultureInfo.InvariantCulture)}";
    var feed = await GetAsync($"/api/app/intent/changes?{queryParam}&limit={limit.ToString(CultureInfo.InvariantCulture)}", token).ConfigureAwait(false);
    var items = feed["changeSets"] as JsonArray ?? feed["items"] as JsonArray ?? new JsonArray();
    var nextNode = feed["next"] ?? feed["cursor"];
    return Content(new JsonObject
    {
      ["items"] = items.DeepClone(),
      ["next"] = items.Count >= limit && nextNode is not null ? nextNode.ToString() : null,
      ["derivations"] = derivations?.DeepClone(),
    });
  }

  private async Task<JsonObject> TidyGetAsync(JsonObject arguments, CancellationToken token)
  {
    var room = Optional(arguments, "room") ?? "place";
    var offset = Offset(arguments);
    var limit = Limit(arguments);
    var from = Optional(arguments, "from") ?? "all";
    string effectiveShow;
    JsonNode raw;
    if (room == "scans")
    {
      effectiveShow = Optional(arguments, "show") ?? "waiting";
      if (effectiveShow is not ("waiting" or "undated" or "dated" or "all"))
      {
        throw new CapabilityProblem("show must be waiting, undated, dated, or all when room is scans.", field: "show");
      }

      raw = await GetAsync($"/api/app/tidy/scans?show={Uri.EscapeDataString(effectiveShow)}&offset={offset.ToString(CultureInfo.InvariantCulture)}&limit={limit.ToString(CultureInfo.InvariantCulture)}", token).ConfigureAwait(false);
    }
    else
    {
      effectiveShow = Optional(arguments, "show") ?? "open";
      if (effectiveShow is not ("open" or "later"))
      {
        throw new CapabilityProblem("show must be open or later when room is place, time, or out.", field: "show");
      }

      var order = Optional(arguments, "order") ?? "newest";
      raw = await GetAsync($"/api/app/tidy/needs?room={Uri.EscapeDataString(room)}&show={Uri.EscapeDataString(effectiveShow)}&order={Uri.EscapeDataString(order)}&from={Uri.EscapeDataString(from)}&offset={offset.ToString(CultureInfo.InvariantCulture)}&limit={limit.ToString(CultureInfo.InvariantCulture)}", token).ConfigureAwait(false);
    }

    JsonArray items;
    int total;
    switch (room)
    {
      case "scans":
        items = (raw["sessions"] as JsonArray)?.DeepClone() as JsonArray ?? new JsonArray();
        total = raw["page"]?["total"]?.GetValue<int>() ?? items.Count;
        break;
      case "place":
        items = (raw["moments"] as JsonArray)?.DeepClone() as JsonArray ?? new JsonArray();
        total = (effectiveShow == "later" ? raw["counts"]?["leftForNowMoments"] : raw["counts"]?["moments"])?.GetValue<int>() ?? items.Count;
        break;
      case "time":
        items = (raw["days"] as JsonArray)?.DeepClone() as JsonArray ?? new JsonArray();
        total = (effectiveShow == "later" ? raw["counts"]?["leftForNowDays"] : raw["counts"]?["days"])?.GetValue<int>() ?? items.Count;
        break;
      default:
        items = new JsonArray();
        if (raw["piles"] is JsonObject pilesObj)
        {
          foreach (var (pileKey, pileVal) in pilesObj)
          {
            var entry = (pileVal as JsonObject)?.DeepClone() as JsonObject ?? new JsonObject();
            entry["pile"] = pileKey;
            items.Add(entry);
          }
        }

        total = items.Count;
        break;
    }
    var hints = new JsonObject();
    if (OptionalDay(arguments, "day") is { } day)
    {
      hints["timeHints"] = await GetAsync($"/api/app/tidy/time-hints?day={day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}&from={Uri.EscapeDataString(from)}", token).ConfigureAwait(false);
    }

    if (Optional(arguments, "session") is { } session)
    {
      hints["scanHints"] = await GetAsync($"/api/app/tidy/scan-hints?session={Uri.EscapeDataString(session)}", token).ConfigureAwait(false);
    }

    if (Optional(arguments, "momentKey") is { } momentKey)
    {
      hints["placePlan"] = await GetAsync($"/api/app/tidy/place-plan?momentKey={Uri.EscapeDataString(momentKey)}&from={Uri.EscapeDataString(from)}", token).ConfigureAwait(false);
    }

    if (OptionalStrings(arguments, "minnexItemIds", maxItems: 2_000) is { Count: > 0 } itemIds)
    {
      var idsArray = new JsonArray(itemIds.Select(i => (JsonNode)i).ToArray());
      hints["captureTimes"] = await PostAsync("/api/app/tidy/capture-times", new JsonObject { ["minnexItemIds"] = idsArray.DeepClone() }, token).ConfigureAwait(false);
    }

    return Content(new JsonObject
    {
      ["room"] = room,
      ["items"] = items,
      ["next"] = NextCursor(offset + items.Count, total),
      ["raw"] = raw.DeepClone(),
      ["hints"] = hints.Count > 0 ? hints : null,
    });
  }

  private Task<JsonObject> ItemsRetimeAsync(JsonObject arguments, CancellationToken token)
  {
    var targets = RequiredStrings(arguments, "minnexItemIds");
    var action = Optional(arguments, "action") ?? "setCaptureTime";
    var payload = action switch
    {
      "setCaptureTime" => CopyKnownFields(arguments, "at", "shiftMinutes", "from", "why"),
      "setCaptureDate" => CopyKnownFields(arguments, "date"),
      "setRoughDate" => CopyKnownFields(arguments, "precision", "year", "month", "season", "fromYear", "toYear", "why", "age", "hint"),
      "keepDateOnly" or "rejectCopyTime" or "clearCaptureTime" => new JsonObject(),
      _ => throw new CapabilityProblem($"Unknown retime action '{action}'.", field: "action"),
    };
    return IntentAsync("photos.items.retime", action, targets, payload, arguments, token, surface: "photo_view", mapField: f => MapTargetsArrayField("minnexItemIds", f));
  }

  private Task<JsonObject> ItemsPlaceAsync(JsonObject arguments, CancellationToken token)
  {
    var action = Optional(arguments, "action") ?? "setPlace";
    if (action == "restoreActivityItems")
    {
      var activityId = Optional(arguments, "activityId") ?? throw new CapabilityProblem("activityId is required when action is restoreActivityItems.", field: "activityId");
      return IntentAsync("photos.items.place", "restoreActivityItems", new[] { activityId }, new JsonObject(), arguments, token, surface: "workout_page", mapField: f => MapSingleTargetField("activityId", f));
    }

    var targets = RequiredStrings(arguments, "minnexItemIds");
    var (payload, surface) = action switch
    {
      "setPlace" => (CopyKnownFields(arguments, "location", "placeId", "userPlaceId", "name", "address", "town", "country", "why", "evidence", "fromFileCopyId"), "photo_view"),
      "clearPlace" or "rejectInferredPlace" => (new JsonObject(), "photo_view"),
      "setRoutePosition" => (CopyKnownFields(arguments, "activityId", "routeSeconds", "location", "km", "elevation"), "workout_page"),
      "keepRoutePosition" or "leaveOutOfActivity" => (CopyKnownFields(arguments, "activityId"), "workout_page"),
      _ => throw new CapabilityProblem($"Unknown place action '{action}'.", field: "action"),
    };
    return IntentAsync("photos.items.place", action, targets, payload, arguments, token, surface: surface, mapField: f => MapTargetsArrayField("minnexItemIds", f));
  }

  private Task<JsonObject> ItemsDescribeAsync(JsonObject arguments, CancellationToken token)
  {
    var targets = RequiredStrings(arguments, "minnexItemIds");
    var action = Required(arguments, "action");
    JsonObject payload;
    switch (action)
    {
      case "setTitle":
      case "setCaption":
        if (!arguments.ContainsKey("text"))
        {
          throw new CapabilityProblem($"text is required when action is {action}.", field: "text");
        }

        payload = new JsonObject { ["text"] = arguments["text"]?.DeepClone() };
        break;
      case "addKeyword":
      case "removeKeyword":
        payload = new JsonObject { ["word"] = Optional(arguments, "word") ?? throw new CapabilityProblem($"word is required when action is {action}.", field: "word") };
        break;
      case "rejectAiKeyword":
        payload = new JsonObject { ["label"] = Optional(arguments, "label") ?? throw new CapabilityProblem("label is required when action is rejectAiKeyword.", field: "label") };
        break;
      case "restoreAiKeywords":
        payload = new JsonObject();
        break;
      default:
        throw new CapabilityProblem($"Unknown describe action '{action}'.", field: "action");
    }

    return IntentAsync(
        "photos.items.describe",
        action,
        targets,
        payload,
        arguments,
        token,
        surface: "photo_view",
        mapField: f => f is "title" or "caption" ? "text" : MapTargetsArrayField("minnexItemIds", f));
  }

  private Task<JsonObject> ItemsTurnAsync(JsonObject arguments, CancellationToken token)
  {
    var targets = RequiredStrings(arguments, "minnexItemIds");
    var quarterTurns = Number(arguments, "quarterTurns", 0, -1, 1);
    if (quarterTurns == 0)
    {
      throw new CapabilityProblem("quarterTurns must be 1 (right) or -1 (left).", field: "quarterTurns");
    }

    return IntentAsync(
        "photos.items.turn",
        "turn",
        targets,
        new JsonObject { ["quarterTurns"] = quarterTurns },
        arguments,
        token,
        surface: "photo_view",
        mapField: f => MapTargetsArrayField("minnexItemIds", f));
  }

  private Task<JsonObject> ItemsSensitivityAsync(JsonObject arguments, CancellationToken token)
  {
    var targets = RequiredStrings(arguments, "minnexItemIds");
    var action = Required(arguments, "action");
    var payload = action switch
    {
      "setSensitivity" => new JsonObject { ["state"] = Optional(arguments, "state") ?? throw new CapabilityProblem("state ('sensitive' or 'not') is required when action is setSensitivity.", field: "state") },
      "clearSensitivity" => new JsonObject(),
      _ => throw new CapabilityProblem($"Unknown sensitivity action '{action}'.", field: "action"),
    };
    return IntentAsync(
        "photos.items.sensitivity",
        action,
        targets,
        payload,
        arguments,
        token,
        surface: "sensitive_filter",
        mapField: f => MapTargetsArrayField("minnexItemIds", f));
  }

  private Task<JsonObject> ItemsClutterAsync(JsonObject arguments, CancellationToken token)
  {
    var targets = RequiredStrings(arguments, "minnexItemIds");
    var action = Required(arguments, "action");
    var payload = action switch
    {
      "leaveForNow" or "takeUpAgain" => new JsonObject { ["room"] = Optional(arguments, "room") ?? throw new CapabilityProblem($"room ('place' or 'time') is required when action is {action}.", field: "room") },
      "leaveOut" or "keepIn" or "markCollage" or "unmarkCollage" or "markNotCollage" or "markScan" or "unmarkScan" or "markNotScan" => new JsonObject(),
      _ => throw new CapabilityProblem($"Unknown clutter action '{action}'.", field: "action"),
    };
    return IntentAsync(
        "photos.items.clutter",
        action,
        targets,
        payload,
        arguments,
        token,
        surface: "tidy_leave_out",
        mapField: f => MapTargetsArrayField("minnexItemIds", f));
  }

  private Task<JsonObject> ItemsFavoriteAsync(JsonObject arguments, CancellationToken token)
  {
    var ids = RequiredStrings(arguments, "minnexItemIds");
    var favorite = OptionalBool(arguments, "favorite") ?? throw new CapabilityProblem("favorite (true or false) is required.", field: "favorite");
    var command = favorite ? "favorite" : "unfavorite";
    return IntentAsync("photos.items.favorite", command, ids, new JsonObject(), arguments, token, surface: "photo_view", mapField: f => MapTargetsArrayField("minnexItemIds", f));
  }

  private Task<JsonObject> CopiesUpdateAsync(JsonObject arguments, CancellationToken token)
  {
    var action = Required(arguments, "action");
    switch (action)
    {
      case "showFileCopy":
      case "splitFileCopy":
      {
        var itemId = Optional(arguments, "minnexItemId") ?? throw new CapabilityProblem($"minnexItemId is required when action is {action}.", field: "minnexItemId");
        var fileCopyId = Optional(arguments, "fileCopyId") ?? throw new CapabilityProblem($"fileCopyId is required when action is {action}.", field: "fileCopyId");
        return IntentAsync("photos.copies.update", action, new[] { itemId }, new JsonObject { ["fileCopyId"] = fileCopyId }, arguments, token, surface: "compare_files", mapField: f => MapSingleTargetField("minnexItemId", f));
      }
      case "joinFileCopy":
      {
        var itemId = Optional(arguments, "minnexItemId") ?? throw new CapabilityProblem("minnexItemId is required when action is joinFileCopy.", field: "minnexItemId");
        var fileCopyId = Optional(arguments, "fileCopyId") ?? throw new CapabilityProblem("fileCopyId is required when action is joinFileCopy.", field: "fileCopyId");
        return IntentAsync(
            "photos.copies.update",
            "joinFileCopy",
            new[] { itemId, fileCopyId },
            new JsonObject(),
            arguments,
            token,
            surface: "compare_files",
            mapField: f => f == "targets[0]" ? "minnexItemId" : f == "targets[1]" ? "fileCopyId" : f);
      }
      case "setFileCopyAside":
      {
        var copyIds = RequiredStrings(arguments, "fileCopyIds");
        var aside = OptionalBool(arguments, "aside") ?? throw new CapabilityProblem("aside (true or false) is required when action is setFileCopyAside.", field: "aside");
        return IntentAsync("photos.copies.update", "setFileCopyAside", copyIds, new JsonObject { ["aside"] = aside }, arguments, token, surface: "compare_files", mapField: f => MapTargetsArrayField("fileCopyIds", f));
      }
      case "markFileCopyEdit":
      {
        var copyIds = RequiredStrings(arguments, "fileCopyIds");
        var edit = OptionalBool(arguments, "edit") ?? throw new CapabilityProblem("edit (true or false) is required when action is markFileCopyEdit.", field: "edit");
        return IntentAsync("photos.copies.update", "markFileCopyEdit", copyIds, new JsonObject { ["edit"] = edit }, arguments, token, surface: "compare_files", mapField: f => MapTargetsArrayField("fileCopyIds", f));
      }
      case "addCopies":
      {
        var itemId = Optional(arguments, "minnexItemId") ?? throw new CapabilityProblem("minnexItemId is required when action is addCopies.", field: "minnexItemId");
        var mergeIds = RequiredStrings(arguments, "minnexItemIds");
        return IntentAsync(
            "photos.copies.update",
            "minnexItems.addCopies",
            new[] { itemId },
            new JsonObject { ["minnexItemIds"] = new JsonArray(mergeIds.Select(i => (JsonNode)i).ToArray()) },
            arguments,
            token,
            surface: "compare_files",
            mapField: f => MapSingleTargetField("minnexItemId", f));
      }
      case "chooseStackCover":
      {
        var itemId = Optional(arguments, "minnexItemId") ?? throw new CapabilityProblem("minnexItemId is required when action is chooseStackCover.", field: "minnexItemId");
        var payload = CopyKnownFields(arguments, "level");
        return IntentAsync("photos.copies.update", "chooseStackCover", new[] { itemId }, payload, arguments, token, surface: "photo_view", mapField: f => MapSingleTargetField("minnexItemId", f));
      }
      case "clearStackCover":
      {
        var stackId = Optional(arguments, "stackId") ?? throw new CapabilityProblem("stackId is required when action is clearStackCover.", field: "stackId");
        return IntentAsync("photos.copies.update", "clearStackCover", new[] { stackId }, new JsonObject(), arguments, token, surface: "photo_view", mapField: f => MapSingleTargetField("stackId", f));
      }
      default:
        throw new CapabilityProblem($"Unknown copies action '{action}'.", field: "action");
    }
  }

  private Task<JsonObject> PlacesSaveAsync(JsonObject arguments, CancellationToken token)
  {
    var action = Required(arguments, "action");
    string[] targets;
    JsonObject payload;
    switch (action)
    {
      case "homes.add":
        targets = Optional(arguments, "targetId") is { } addTarget ? new[] { addTarget } : Array.Empty<string>();
        payload = CopyKnownFields(arguments, "homeId", "kind", "location", "radius", "label", "from", "to", "stays", "makeRoom");
        break;
      case "homes.update":
        targets = new[] { Optional(arguments, "targetId") ?? throw new CapabilityProblem("targetId (homeId) is required for homes.update.", field: "targetId") };
        payload = CopyKnownFields(arguments, "kind", "location", "radius", "label", "from", "to", "addStays", "stays", "removeStays", "makeRoom");
        break;
      case "homes.remove":
      case "workplaces.remove":
      case "venues.remove":
        targets = new[] { Optional(arguments, "targetId") ?? throw new CapabilityProblem($"targetId is required for {action}.", field: "targetId") };
        payload = new JsonObject();
        break;
      case "homes.rejectMember":
        targets = new[]
        {
          Optional(arguments, "targetId") ?? throw new CapabilityProblem("targetId (homeId) is required for homes.rejectMember.", field: "targetId"),
          Optional(arguments, "secondTargetId") ?? throw new CapabilityProblem("secondTargetId (personId) is required for homes.rejectMember.", field: "secondTargetId"),
        };
        payload = new JsonObject();
        break;
      case "workplaces.add":
        targets = Array.Empty<string>();
        payload = CopyKnownFields(arguments, "name", "type", "offices", "people");
        break;
      case "workplaces.update":
        targets = new[] { Optional(arguments, "targetId") ?? throw new CapabilityProblem("targetId (workplaceId) is required for workplaces.update.", field: "targetId") };
        payload = CopyKnownFields(arguments, "name", "type", "offices", "people", "stints", "removeStints", "removeOffices");
        break;
      case "venues.add":
        targets = Array.Empty<string>();
        payload = CopyKnownFields(arguments, "name", "kind", "location", "radius", "address", "town", "country");
        break;
      case "venues.update":
        targets = new[] { Optional(arguments, "targetId") ?? throw new CapabilityProblem("targetId (userPlaceId) is required for venues.update.", field: "targetId") };
        payload = CopyKnownFields(arguments, "name", "kind", "location", "radius", "address", "town", "country");
        break;
      case "places.dismissSuggestion":
        targets = Array.Empty<string>();
        payload = CopyKnownFields(arguments, "location", "radius");
        break;
      default:
        throw new CapabilityProblem($"Unknown saved-place action '{action}'.", field: "action");
    }

    return IntentAsync(
        "photos.places.save",
        action,
        targets,
        payload,
        arguments,
        token,
        surface: "what_is_this_place",
        mapField: f => f == "targets[1]" ? "secondTargetId" : MapSingleTargetField("targetId", f));
  }

  private Task<JsonObject> DerivativesManageAsync(JsonObject arguments, CancellationToken token)
  {
    var action = Required(arguments, "action");
    switch (action)
    {
      case "create":
      {
        var itemId = Optional(arguments, "minnexItemId") ?? throw new CapabilityProblem("minnexItemId is required when action is create.", field: "minnexItemId");
        if (arguments["recipe"] is not JsonObject)
        {
          throw new CapabilityProblem("recipe object is required when action is create.", field: "recipe");
        }

        var payload = CopyKnownFields(arguments, "recipe", "replaces", "from");
        return IntentAsync("photos.derivatives.manage", "derivatives.create", new[] { itemId }, payload, arguments, token, surface: "photo_view", mapField: f => MapSingleTargetField("minnexItemId", f));
      }
      case "delete":
      {
        var derivativeId = Optional(arguments, "derivativeId") ?? throw new CapabilityProblem("derivativeId is required when action is delete.", field: "derivativeId");
        return IntentAsync("photos.derivatives.manage", "derivatives.delete", new[] { derivativeId }, new JsonObject(), arguments, token, surface: "photo_view", mapField: f => MapSingleTargetField("derivativeId", f));
      }
      case "keepStudio":
      {
        var itemId = Optional(arguments, "minnexItemId") ?? throw new CapabilityProblem("minnexItemId is required when action is keepStudio.", field: "minnexItemId");
        var jobId = Optional(arguments, "jobId") ?? throw new CapabilityProblem("jobId is required when action is keepStudio.", field: "jobId");
        return IntentAsync("photos.derivatives.manage", "derivatives.keepStudio", new[] { itemId }, new JsonObject { ["job"] = jobId }, arguments, token, surface: "photo_view", mapField: f => f is "job" or "command" ? "jobId" : MapSingleTargetField("minnexItemId", f));
      }
      case "studioStart":
      case "studioCancel":
      case "studioKeep":
      case "studioDiscard":
        return RunStudioActionAsync(action, arguments, token);
      default:
        throw new CapabilityProblem($"Unknown derivatives action '{action}'.", field: "action");
    }
  }

  private Task<JsonObject> RunStudioActionAsync(string action, JsonObject arguments, CancellationToken token) =>
      RunIdempotentAsync("photos.derivatives.manage", arguments, async ct =>
      {
        var dryRun = IsDryRun(arguments);
        if (action == "studioStart")
        {
          var itemId = Optional(arguments, "minnexItemId") ?? throw new CapabilityProblem("minnexItemId is required when action is studioStart.", field: "minnexItemId");
          var tool = Optional(arguments, "tool") ?? throw new CapabilityProblem("tool is required when action is studioStart.", field: "tool");
          if (!Studio.StudioTools.IsTool(tool))
          {
            throw new CapabilityProblem($"Unknown Studio tool '{tool}'.", field: "tool");
          }

          var quality = Optional(arguments, "quality");
          if (quality is not null and not (Studio.StudioTools.PreviewQuality or Studio.StudioTools.FinalQuality))
          {
            throw new CapabilityProblem($"quality must be {Studio.StudioTools.PreviewQuality} or {Studio.StudioTools.FinalQuality}.", field: "quality");
          }

          if (dryRun)
          {
            try
            {
              _ = await GetAsync($"/api/app/minnex-items/{Uri.EscapeDataString(itemId)}", ct).ConfigureAwait(false);
            }
            catch (CapabilityProblem problem) when (problem.Field is null)
            {
              throw new CapabilityProblem(problem.Message, problem.Code, field: "minnexItemId", hint: problem.Hint);
            }

            return new JsonObject
            {
              ["changeId"] = null,
              ["summary"] = $"Dry run: Studio tool '{tool}' would be started on {itemId}.",
              ["dryRun"] = true,
            };
          }

          var body = new JsonObject { ["tool"] = tool };
          if (arguments["params"] is JsonObject p)
          {
            body["params"] = p.DeepClone();
          }

          if (Optional(arguments, "quality") is { } q)
          {
            body["quality"] = q;
          }

          if (Optional(arguments, "from") is { } f)
          {
            body["from"] = f;
          }

          var started = await PostAsync($"/api/app/photos/{Uri.EscapeDataString(itemId)}/studio", body, ct).ConfigureAwait(false);
          var jobId = started["job"]?["id"]?.GetValue<string>();
          return new JsonObject
          {
            ["changeId"] = jobId,
            ["summary"] = $"Started Studio tool '{tool}' on {itemId}: job {jobId}.",
            ["dryRun"] = false,
          };
        }

        var targetJob = Optional(arguments, "jobId") ?? throw new CapabilityProblem($"jobId is required when action is {action}.", field: "jobId");
        var verb = action switch { "studioCancel" => "cancel", "studioKeep" => "keep", _ => "discard" };
        if (dryRun)
        {
          _ = await GetAsync($"/api/app/studio/jobs/{Uri.EscapeDataString(targetJob)}", ct).ConfigureAwait(false);
          return new JsonObject
          {
            ["changeId"] = null,
            ["summary"] = $"Dry run: Studio job {targetJob} would run '{verb}'.",
            ["dryRun"] = true,
          };
        }

        await PostAsync($"/api/app/studio/jobs/{Uri.EscapeDataString(targetJob)}/{verb}", new JsonObject(), ct).ConfigureAwait(false);
        return new JsonObject
        {
          ["changeId"] = targetJob,
          ["summary"] = $"Studio job {targetJob}: {verb} completed.",
          ["dryRun"] = false,
        };
      }, token);

  private Task<JsonObject> ChangesUndoAsync(JsonObject arguments, CancellationToken token)
  {
    var payload = CopyKnownFields(arguments, "changeSetId", "group", "session", "logId", "field");
    if (payload.Count != 1)
    {
      throw new CapabilityProblem("Provide exactly one of changeSetId, group, session, logId, or field.", field: "changeSetId");
    }

    var targets = payload.ContainsKey("field") ? RequiredStrings(arguments, "minnexItemIds") : Array.Empty<string>();
    return IntentAsync("photos.changes.undo", "undo", targets, payload, arguments, token, surface: "engine", mapField: f => MapTargetsArrayField("minnexItemIds", f));
  }

  private Task<JsonObject> ChangesRedoAsync(JsonObject arguments, CancellationToken token)
  {
    var payload = CopyKnownFields(arguments, "changeSetId", "group", "logId", "field");
    if (payload.Count != 1)
    {
      throw new CapabilityProblem("Provide exactly one of changeSetId, group, logId, or field.", field: "changeSetId");
    }

    var targets = payload.ContainsKey("field") ? RequiredStrings(arguments, "minnexItemIds") : Array.Empty<string>();
    var command = payload.ContainsKey("logId") || payload.ContainsKey("field") ? "putBack" : "undo";
    return IntentAsync("photos.changes.redo", command, targets, payload, arguments, token, surface: "engine", mapField: f => MapTargetsArrayField("minnexItemIds", f));
  }
}
