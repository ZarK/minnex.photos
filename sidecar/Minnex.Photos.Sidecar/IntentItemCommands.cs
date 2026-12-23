using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Commands about minnex items and their file copies (engine contract 4.3.1 to 4.3.7 and 4.3.9):
/// capture time, place, file copies, stacks, details, sensitivity, Tidy and the export.
/// </summary>
internal static class IntentItemCommands
{
  /// <summary>The earliest year of a capture time.</summary>
  public const int FirstCaptureYear = 1826;

  /// <summary>The earliest year of a rough date.</summary>
  public const int FirstRoughYear = 1850;

  public const int MaxTitleLength = 500;
  public const int MaxCaptionLength = 5_000;
  public const int MaxKeywordLength = 100;

  /// <summary>Why a place was given: the placing reasons of Tidy, and how the photo view sets one.</summary>
  public static readonly string[] PlaceReasons =
  {
    "time", "like", "day", "near", "person", "home", "usual", "visit", "name", "you", "seq", "sday", "now", "hand",
    "search", "map", "from_file_copy",
  };

  private static readonly string[] Precisions = { "month", "season", "year", "range", "about" };
  private static readonly string[] Seasons = { "winter", "spring", "summer", "autumn" };
  private static readonly string[] RoughHints = { "own_answers", "face_ages", "similar_photos", "folder_name" };

  private static readonly Dictionary<string, string> SensitivityStates = new(StringComparer.Ordinal)
  {
    ["not"] = "not_sensitive",
    ["sensitive"] = "sensitive",
  };

  private static readonly Dictionary<string, string> Rooms = new(StringComparer.Ordinal)
  {
    ["place"] = "where",
    ["time"] = "when",
  };

  public static void SetCaptureTime(IntentCommandContext c)
  {
    c.Payload.AllowOnly("at", "shiftMinutes", "from", "why");
    var items = c.MinnexItemTargets();
    var hasAt = c.Payload.Has("at");
    if (hasAt == c.Payload.Has("shiftMinutes"))
    {
      throw new IntentValidationException(c.Payload.Field("at"), "Give either at or shiftMinutes.");
    }

    if (!hasAt)
    {
      MoveCaptureTimes(c, items);
      return;
    }

    var at = CaptureDateTime(c, "at");
    var why = c.Payload.OptionalChoice("why", new[] { "hand", "like" }) ?? "hand";
    var value = new JsonObject { ["kind"] = "datetime", ["localDateTime"] = IntentText.FormatLocalDateTime(at), ["how"] = "by_hand" };
    if (c.Payload.OptionalString("from") is { } from)
    {
      if (c.Services.Targets.FindFileCopy(c.Write, from) is { } copy)
      {
        if (items.Any(item => item.Id != copy.MinnexItemId))
        {
          throw new IntentValidationException(c.Payload.Field("from"), "A time taken from a file copy must be one of the minnex item's own file copies.");
        }

        value["how"] = "from_file_copy";
        value["sourceFileCopyId"] = copy.Id;
        c.Action = "time.from_file_copy";
      }
      else
      {
        var source = c.Services.Targets.FindMinnexItem(c.Write, from)
            ?? throw new IntentValidationException(c.Payload.Field("from"), $"No minnex item or file copy '{from}' exists.");
        value["how"] = "look_alike";
        value["sourceMinnexItemId"] = source.Id;
        c.Action = "time.from_look_alike";
      }
    }

    if (why == "like" && value["sourceMinnexItemId"] is null)
    {
      throw new IntentValidationException(c.Payload.Field("from"), "A time put where its look-alikes are names the look-alike minnex item.");
    }

    var changed = c.SetForItems(items, "capture_time", value);
    c.Label = $"Date set for {IntentCommandContext.Count(changed, "photo", "photos")}";
    c.Write.Queue(IntentWriteKind.CaptureTime);
  }

  public static void SetCaptureDate(IntentCommandContext c)
  {
    c.Payload.AllowOnly("date");
    var items = c.MinnexItemTargets();
    var text = c.Payload.RequiredString("date");
    if (!IntentText.TryParseDate(text, out var date))
    {
      throw new IntentValidationException(c.Payload.Field("date"), "date must be a day, YYYY-MM-DD.");
    }

    RequireCaptureRange(c, c.Payload.Field("date"), date.ToDateTime(TimeOnly.MinValue));
    var value = new JsonObject { ["kind"] = "date", ["date"] = text, ["how"] = "by_hand" };
    var changed = c.SetForItems(items, "capture_time", value);
    c.Label = $"Date set for {IntentCommandContext.Count(changed, "photo", "photos")}";
    c.Write.Queue(IntentWriteKind.CaptureTime);
  }

  public static void SetRoughDate(IntentCommandContext c)
  {
    c.Payload.AllowOnly("precision", "year", "month", "season", "fromYear", "toYear", "why", "age", "hint");
    var items = c.MinnexItemTargets();
    var why = c.Payload.OptionalChoice("why", new[] { "hand", "age" }) ?? "hand";
    JsonObject value;
    if (why == "age")
    {
      if (new[] { "precision", "year", "month", "season", "fromYear", "toYear", "hint" }.FirstOrDefault(c.Payload.Has) is { } extra)
      {
        throw new IntentValidationException(c.Payload.Field(extra), "An age answer takes its date from the person's birth value.");
      }

      value = RoughDateFromAge(c);
      c.Action = "time.set_by_age";
    }
    else
    {
      if (c.Payload.Has("age"))
      {
        throw new IntentValidationException(c.Payload.Field("age"), "An age needs why = age.");
      }

      value = RoughDate(c);
      value["how"] = "by_hand";
      if (c.Payload.OptionalChoice("hint", RoughHints) is { } hint)
      {
        value["hint"] = hint;
      }
    }

    var changed = c.SetForItems(items, "capture_time", value);
    c.Label = $"Rough date set for {IntentCommandContext.Count(changed, "photo", "photos")}";
    c.Write.Queue(IntentWriteKind.CaptureTime);
  }

  public static void KeepDateOnly(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    var items = c.MinnexItemTargets();
    var changed = c.SetForItems(items, "capture_time", new JsonObject { ["kind"] = "date_kept", ["how"] = "by_hand" });
    c.Label = $"Only the date kept for {IntentCommandContext.Count(changed, "photo", "photos")}";
    c.Write.Queue(IntentWriteKind.CaptureTime);
  }

  public static void RejectCopyTime(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    var items = c.MinnexItemTargets();
    var times = new Dictionary<string, IntentCopyTime>(StringComparer.Ordinal);
    for (var index = 0; index < items.Count; index++)
    {
      times[items[index].Id] = c.Services.Evidence?.CopyTime(c.Write, items[index].Id)
          ?? throw new IntentValidationException(IntentCommandContext.TargetField(index), "The minnex item has no time from a look-alike copy.");
    }

    c.SetForItems(items, "time_rejection", item => new JsonObject
    {
      ["sourceMinnexItemId"] = times[item.Id].SourceMinnexItemId,
      ["value"] = times[item.Id].Value,
    });
    c.Label = "Time from a look-alike copy removed";
    c.Write.Queue(IntentWriteKind.CaptureTime);
  }

  public static void ClearCaptureTime(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    var items = c.MinnexItemTargets();
    var changed = c.SetForItems(items, "capture_time", (JsonNode?)null);
    c.Label = $"Time from the files again for {IntentCommandContext.Count(changed, "photo", "photos")}";
    c.Write.Queue(IntentWriteKind.CaptureTime);
  }

  public static void SetPlace(IntentCommandContext c)
  {
    c.Payload.AllowOnly("location", "placeId", "userPlaceId", "name", "address", "town", "country", "why", "evidence", "fromFileCopyId");
    var items = c.MinnexItemTargets();
    var (lat, lon) = c.Payload.RequiredLocation("location");
    var placeId = c.Payload.OptionalString("placeId", 200);
    var userPlaceId = c.Payload.OptionalString("userPlaceId", 200);
    var name = c.Payload.OptionalString("name", 200);
    if (new[] { placeId, userPlaceId, name }.Count(value => !string.IsNullOrEmpty(value)) > 1)
    {
      throw new IntentValidationException(c.Payload.Field("placeId"), "Give at most one of placeId, userPlaceId and name.");
    }

    var why = c.Payload.OptionalChoice("why", PlaceReasons) ?? "hand";
    var evidence = c.Payload.OptionalStrings("evidence", maxCount: 40);
    var value = new JsonObject { ["lat"] = lat, ["lon"] = lon, ["how"] = why };
    if (!string.IsNullOrEmpty(placeId))
    {
      value["placeId"] = placeId;
    }

    if (!string.IsNullOrEmpty(userPlaceId))
    {
      value["userPlaceId"] = c.Entity(IntentTargetKind.UserPlace, userPlaceId, c.Payload.Field("userPlaceId"));
    }

    if (c.Payload.OptionalString("address", 500) is { Length: > 0 } address)
    {
      value["address"] = address;
    }

    if (c.Payload.OptionalString("fromFileCopyId") is { } fromFileCopyId)
    {
      var copy = c.FileCopy(fromFileCopyId, c.Payload.Field("fromFileCopyId"));
      if (items.Any(item => item.Id != copy.MinnexItemId))
      {
        throw new IntentValidationException(c.Payload.Field("fromFileCopyId"), "The GPS of a file copy can place only the minnex item it belongs to.");
      }

      value["sourceFileCopyId"] = copy.Id;
      value["how"] = "from_file_copy";
      c.Action = "place.from_file_copy";
    }

    if (evidence is not null)
    {
      var ids = new JsonArray();
      for (var index = 0; index < evidence.Count; index++)
      {
        ids.Add(c.MinnexItem(evidence[index], $"{c.Payload.Field("evidence")}[{index.ToString(CultureInfo.InvariantCulture)}]").Id);
      }

      value["evidence"] = ids;
    }

    if (!string.IsNullOrEmpty(name))
    {
      var spot = c.Write.NewId("user_place");
      IntentPlaceCommands.CreateUserPlace(c, spot, name, "spot", (lat, lon), radius: null, value["address"]?.GetValue<string>(), c.Payload.OptionalString("town", 200), c.Payload.OptionalString("country", 200));
      value["userPlaceId"] = spot;
      c.Write.AddCreated("userPlaceId", spot);
      c.Write.Queue(IntentWriteKind.UserPlaces);
    }

    JsonNode? reason = why == "hand" && value["evidence"] is null
        ? null
        : new JsonObject { ["kind"] = why, ["evidence"] = value["evidence"]?.DeepClone() };
    var changed = c.SetForItems(items, "place", value, reason);
    c.Label = $"{IntentCommandContext.Count(changed, "photo", "photos")} placed";
    c.Write.Queue(IntentWriteKind.Place);
  }

  public static void ClearPlace(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    var items = c.MinnexItemTargets();
    var changed = c.SetForItems(items, "place", (JsonNode?)null);
    c.Label = $"Place from the files again for {IntentCommandContext.Count(changed, "photo", "photos")}";
    c.Write.Queue(IntentWriteKind.Place);
  }

  public static void RejectInferredPlace(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    var item = c.SingleMinnexItemTarget();
    var inferred = c.Services.Evidence?.InferredPlace(c.Write, item.Id)
        ?? throw new IntentValidationException(IntentCommandContext.TargetField(0), "The minnex item has no inferred place.");
    c.SetForItems(new[] { item }, "place_rejection", _ => new JsonObject
    {
      ["source"] = inferred.Source,
      ["lat"] = inferred.Latitude,
      ["lon"] = inferred.Longitude,
    });
    c.Label = "Inferred place removed";
    c.Write.Queue(IntentWriteKind.Place);
  }

  public static void ShowFileCopy(IntentCommandContext c)
  {
    c.Payload.AllowOnly("fileCopyId");
    var item = c.SingleMinnexItemTarget();
    var copy = c.FileCopy(c.Payload.RequiredString("fileCopyId"), c.Payload.Field("fileCopyId"));
    if (copy.MinnexItemId != item.Id)
    {
      throw new IntentValidationException(c.Payload.Field("fileCopyId"), "The file copy does not belong to the minnex item.");
    }

    if (c.Write.Read(IntentKey.Of(IntentTargetKind.FileCopy, copy.Id, "set_aside")) is not null)
    {
      throw new IntentValidationException(c.Payload.Field("fileCopyId"), "A file copy that is set aside cannot show the photo.");
    }

    c.SetForItems(new[] { item }, "canonical_copy", _ => new JsonObject { ["fileCopyId"] = copy.Id });
    c.Label = $"Shown from {copy.FileName}";
    c.Write.Queue(IntentWriteKind.ShownCopy);
  }

  public static void SetFileCopyAside(IntentCommandContext c)
  {
    c.Payload.AllowOnly("aside");
    c.RequireTargets("one or more file copies");
    var aside = c.Payload.RequiredBoolean("aside");
    var copies = c.Targets.Select((id, index) => c.FileCopy(id, IntentCommandContext.TargetField(index))).DistinctBy(copy => copy.Id).ToArray();
    foreach (var copy in copies)
    {
      c.Write.Set(IntentKey.Of(IntentTargetKind.FileCopy, copy.Id, "set_aside"), aside ? JsonValue.Create(true) : null, minnexItemId: copy.MinnexItemId);
    }

    c.Action = aside ? "copies.set_aside" : "copies.use_again";
    c.Label = copies.Length == 1
        ? $"{copies[0].FileName} {(aside ? "set aside" : "used again")}"
        : $"{IntentCommandContext.Count(copies.Length, "file", "files")} {(aside ? "set aside" : "used again")}";
    c.Write.Queue(IntentWriteKind.FileCopies);
  }

  public static void MarkFileCopyEdit(IntentCommandContext c)
  {
    c.Payload.AllowOnly("edit");
    c.RequireTargets("one or more file copies");
    var edit = c.Payload.RequiredBoolean("edit");
    var copies = c.Targets.Select((id, index) => c.FileCopy(id, IntentCommandContext.TargetField(index))).DistinctBy(copy => copy.Id).ToArray();
    foreach (var copy in copies)
    {
      c.Write.Set(IntentKey.Of(IntentTargetKind.FileCopy, copy.Id, "marked_edit"), edit ? JsonValue.Create(true) : null, minnexItemId: copy.MinnexItemId);
    }

    c.Action = edit ? "copies.mark_edit" : "copies.unmark_edit";
    c.Label = copies.Length == 1
        ? $"{copies[0].FileName} {(edit ? "marked as an edit" : "no longer marked as an edit")}"
        : $"{IntentCommandContext.Count(copies.Length, "file", "files")} {(edit ? "marked as an edit" : "no longer marked as an edit")}";
  }

  public static void SplitFileCopy(IntentCommandContext c)
  {
    c.Payload.AllowOnly("fileCopyId");
    var item = c.SingleMinnexItemTarget();
    var copy = c.FileCopy(c.Payload.RequiredString("fileCopyId"), c.Payload.Field("fileCopyId"));
    var copies = c.Services.Targets.FileCopiesOf(c.Write, item.Id);
    if (copy.MinnexItemId != item.Id || copies.All(other => other.Id != copy.Id))
    {
      throw new IntentValidationException(c.Payload.Field("fileCopyId"), "The file copy does not belong to the minnex item.");
    }

    if (copies.Count < 2)
    {
      throw new IntentValidationException(IntentCommandContext.TargetField(0), "Only a minnex item with two or more file copies can be split.");
    }

    var identity = c.Services.Identity
        ?? throw new IntentValidationException("command", "This library cannot move file copies between minnex items.");
    var newItemId = identity.SplitFileCopy(c.Write, item.Id, copy.Id);
    // The reason names the file copy that moved, so the undo of the split can join it again.
    var reason = new JsonObject { ["split"] = new JsonObject { ["fileCopyId"] = copy.Id, ["newMinnexItemId"] = newItemId } };
    foreach (var remaining in copies.Where(other => other.Id != copy.Id))
    {
      c.Write.Set(IntentKey.Pair(IntentTargetKind.FileCopyPair, copy.Id, remaining.Id, "decision"), new JsonObject { ["decision"] = "not_same_photo" }, minnexItemId: item.Id, reason: reason.DeepClone());
    }

    IntentCarry.CopyToSplit(c.Write, item.Id, newItemId);
    IntentCarry.MoveDrawnFaces(c.Write, copy.Id, newItemId);
    IntentCarry.CopyFacesToSplit(c.Write, item.Id, newItemId);
    // A choice to show the moved file copy no longer names a file copy of this minnex item.
    if (c.Write.ReadNode(IntentKey.Of(IntentTargetKind.MinnexItem, item.Id, "canonical_copy"))?["fileCopyId"]?.GetValue<string>() == copy.Id)
    {
      c.Write.Set(IntentKey.Of(IntentTargetKind.MinnexItem, item.Id, "canonical_copy"), null, minnexItemId: item.Id, actor: IntentActor.Engine);
    }

    c.Write.Touch(newItemId, null);
    c.Write.AddCreated("minnexItemId", newItemId);
    c.Label = $"{copy.FileName} is not this photo";
    c.Write.Queue(IntentWriteKind.FileCopies);
  }

  public static void JoinFileCopy(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    c.RequireTargetCount(2, "a minnex item and the file copy that is this photo");
    var item = c.MinnexItem(c.Targets[0], IntentCommandContext.TargetField(0));
    var copy = c.FileCopy(c.Targets[1], IntentCommandContext.TargetField(1));
    if (copy.MinnexItemId == item.Id)
    {
      throw new IntentValidationException(IntentCommandContext.TargetField(1), "The file copy already belongs to the minnex item.");
    }

    var identity = c.Services.Identity
        ?? throw new IntentValidationException("command", "This library cannot move file copies between minnex items.");
    JoinCopy(c.Write, c.Services, identity, item.Id, copy);
    c.Label = $"Reverted: {copy.FileName} is not this photo";
    c.Write.Queue(IntentWriteKind.FileCopies);
  }

  /// <summary>
  /// "It is this photo": removes the pair decisions between the file copy and the minnex item's
  /// file copies (decisions with copies of other minnex items stay), joins the file copy with its
  /// faces, carries the intent of a minnex item it leaves empty, and folds the faces found on the
  /// joined file into the faces of the file the minnex item shows. Each change names the join, so
  /// its undo can move the file out again (<see cref="IntentUndo"/>).
  /// </summary>
  public static void JoinCopy(IntentWriteContext write, IntentServices services, IIntentIdentityOperations identity, string minnexItemId, IntentFileCopy copy)
  {
    var before = write.ChangeCount;
    var itemCopies = services.Targets.FileCopiesOf(write, minnexItemId).Select(other => other.Id).ToHashSet(StringComparer.Ordinal);
    var command = write.Command("""
        SELECT file_copy_a_id, file_copy_b_id FROM file_copy_pair_decisions WHERE file_copy_a_id = $id AND decision = 'not_same_photo'
        UNION ALL SELECT file_copy_a_id, file_copy_b_id FROM file_copy_pair_decisions WHERE file_copy_b_id = $id AND decision = 'not_same_photo';
        """);
    command.Parameters.AddWithValue("$id", copy.Id);
    var pairs = new List<(string A, string B)>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        pairs.Add((reader.GetString(0), reader.GetString(1)));
      }
    }

    foreach (var (a, b) in pairs.Where(pair => itemCopies.Contains(pair.A == copy.Id ? pair.B : pair.A)))
    {
      write.Set(new IntentKey(IntentTargetKind.FileCopyPair, a, b, "decision"), null, minnexItemId: minnexItemId);
    }

    var retired = identity.JoinFileCopy(write, minnexItemId, copy.Id);
    IntentCarry.MoveDrawnFaces(write, copy.Id, minnexItemId);
    if (retired is not null)
    {
      IntentCarry.Merge(write, services.Targets, minnexItemId, retired);
    }
    else
    {
      // The file brought its faces; the photo asks about each face once.
      IntentCarry.FoldCopyFaces(write, minnexItemId);
    }

    write.Explain(before, new JsonObject { ["join"] = new JsonObject { ["fileCopyId"] = copy.Id, ["minnexItemId"] = minnexItemId } });
    write.Touch(minnexItemId, null);
  }

  public static void AddCopies(IntentCommandContext c)
  {
    c.Payload.AllowOnly("minnexItemIds");
    c.RequireTargetCount(1, "a minnex item");
    RequireNotDeleted(c.Write, c.Targets[0], IntentCommandContext.TargetField(0));
    var selected = c.SingleMinnexItemTarget();

    var rawIds = ReadAddCopyIds(c.Payload);
    var added = new List<IntentMinnexItem>(rawIds.Count);
    var seen = new HashSet<string>(StringComparer.Ordinal);
    for (var i = 0; i < rawIds.Count; i++)
    {
      var field = $"{c.Payload.Field("minnexItemIds")}[{i.ToString(CultureInfo.InvariantCulture)}]";
      var rawId = rawIds[i];
      RequireNotDeleted(c.Write, rawId, field);
      var item = c.Services.Targets.FindMinnexItem(c.Write, rawId)
          ?? throw new IntentValidationException(field, $"Photo '{rawId}' was not found.");
      if (item.Id == selected.Id)
      {
        throw new IntentValidationException(field, "A photo cannot be added as a copy of itself.");
      }

      if (seen.Add(item.Id))
      {
        added.Add(item);
      }
    }

    var identity = c.Services.Identity
        ?? throw new IntentValidationException("command", "This library cannot move file copies between minnex items.");

    var selectedCopies = c.Services.Targets.FileCopiesOf(c.Write, selected.Id);
    var addedCopies = new Dictionary<string, IReadOnlyList<IntentFileCopy>>(StringComparer.Ordinal);
    var snapshots = new Dictionary<string, RetiredMinnexItem>(StringComparer.Ordinal)
    {
      [selected.Id] = identity.SnapshotMinnexItem(c.Write, selected.Id),
    };
    foreach (var item in added)
    {
      addedCopies[item.Id] = c.Services.Targets.FileCopiesOf(c.Write, item.Id);
      snapshots[item.Id] = identity.SnapshotMinnexItem(c.Write, item.Id);
    }

    foreach (var item in added)
    {
      foreach (var s in selectedCopies)
      {
        foreach (var a in addedCopies[item.Id])
        {
          c.Write.Set(
              IntentKey.Pair(IntentTargetKind.FileCopyPair, s.Id, a.Id, "decision"),
              new JsonObject { ["decision"] = "same_photo" },
              minnexItemId: selected.Id);
        }
      }
    }

    var copiesByItem = new Dictionary<string, List<IntentFileCopy>>(StringComparer.Ordinal)
    {
      [selected.Id] = selectedCopies.ToList(),
    };
    foreach (var item in added)
    {
      copiesByItem[item.Id] = addedCopies[item.Id].ToList();
    }

    var current = selected.Id;
    foreach (var item in added)
    {
      var survivor = identity.MergeMinnexItems(c.Write, current, item.Id)
          ?? throw new InvalidOperationException($"Could not join '{item.Id}' with '{current}'.");
      var retired = survivor == current ? item.Id : current;
      if (copiesByItem.TryGetValue(retired, out var movedCopies))
      {
        foreach (var copy in movedCopies)
        {
          IntentCarry.MoveDrawnFaces(c.Write, copy.Id, survivor);
        }

        copiesByItem[survivor].AddRange(movedCopies);
        copiesByItem.Remove(retired);
      }

      IntentCarry.Merge(c.Write, c.Services.Targets, survivor, retired);
      current = survivor;
    }

    c.Write.Explain(0, BuildAddCopiesReason(current, snapshots));
    c.Write.Touch(current, null);
    c.Write.AddCreated("minnexItemId", current);
    c.Write.Queue(IntentWriteKind.FileCopies);
    c.Label = added.Count == 1
        ? $"{snapshots[added[0].Id].DisplayName} added as a copy"
        : $"{IntentCommandContext.Count(added.Count, "photo", "photos")} added as copies";
  }

  internal static JsonObject BuildAddCopiesReason(string survivorId, IReadOnlyDictionary<string, RetiredMinnexItem> snapshots)
  {
    var from = new JsonObject();
    foreach (var (id, snapshot) in snapshots)
    {
      from[id] = SerializeSnapshot(snapshot);
    }

    return new JsonObject
    {
      ["addCopies"] = new JsonObject
      {
        ["minnexItemId"] = survivorId,
        ["from"] = from,
      },
    };
  }

  internal static JsonObject SerializeSnapshot(RetiredMinnexItem item) => new()
  {
    ["id"] = item.Id,
    ["ordinal"] = item.Ordinal,
    ["createdAt"] = item.CreatedAt,
    ["displayName"] = item.DisplayName,
    ["canonicalFileCopyId"] = item.CanonicalFileCopyId,
    ["hasUserIntent"] = item.HasUserIntent,
    ["fileCopyIds"] = new JsonArray(item.FileCopyIds.Select(id => (JsonNode?)id).ToArray()),
    ["aliasIds"] = new JsonArray(item.AliasIds.Select(id => (JsonNode?)id).ToArray()),
    ["eventIds"] = new JsonArray(item.EventIds.Select(id => (JsonNode?)id).ToArray()),
  };

  internal static RetiredMinnexItem DeserializeSnapshot(JsonObject obj) => new(
      obj["id"]!.GetValue<string>(),
      obj["ordinal"]!.GetValue<long>(),
      obj["createdAt"]!.GetValue<string>(),
      obj["displayName"]!.GetValue<string>(),
      obj["canonicalFileCopyId"]!.GetValue<string>(),
      obj["hasUserIntent"]!.GetValue<bool>(),
      obj["fileCopyIds"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray(),
      obj["aliasIds"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray(),
      obj["eventIds"]!.AsArray().Select(n => n!.GetValue<long>()).ToArray());

  private static IReadOnlyList<string> ReadAddCopyIds(IntentPayload payload)
  {
    var field = payload.Field("minnexItemIds");
    if (payload.OptionalElement("minnexItemIds") is not { ValueKind: JsonValueKind.Array } array)
    {
      throw new IntentValidationException(field, "minnexItemIds is a list of one or more photo ids.");
    }

    var count = array.GetArrayLength();
    if (count == 0 || count > 100_000)
    {
      throw new IntentValidationException(field, "minnexItemIds is a list of one or more photo ids.");
    }

    var ids = new List<string>(count);
    foreach (var element in array.EnumerateArray())
    {
      if (element.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(element.GetString()))
      {
        throw new IntentValidationException(field, "minnexItemIds is a list of one or more photo ids.");
      }

      ids.Add(element.GetString()!.Trim());
    }

    return ids;
  }

  private static void RequireNotDeleted(IntentWriteContext write, string id, string field)
  {
    var hasTable = write.Command("SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'minnex_items';");
    if (hasTable.ExecuteScalar() is null)
    {
      return;
    }

    var check = write.Command("""
        SELECT state FROM minnex_items
        WHERE id = COALESCE((SELECT minnex_item_id FROM minnex_item_aliases WHERE alias_id = $id), $id);
        """);
    check.Parameters.AddWithValue("$id", id);
    if (check.ExecuteScalar() is string state && state == "deleted")
    {
      throw new IntentValidationException(field, $"Photo '{id}' is deleted.");
    }
  }

  public static void ChooseStackCover(IntentCommandContext c)
  {
    c.Payload.AllowOnly("level");
    var level = StackLevelOf(c);
    var item = c.SingleMinnexItemTarget();
    if (c.Services.Evidence is not { } evidence || evidence.StackOf(c.Write, item.Id, level) is not { } stackId)
    {
      throw new IntentValidationException(IntentCommandContext.TargetField(0), "The minnex item is in no stack.");
    }

    // One choice per stack: choosing clears the choice of the other members, of the smaller stacks inside it too.
    foreach (var member in evidence.StackMembers(c.Write, stackId).Where(member => member != item.Id))
    {
      c.Write.Set(IntentKey.Of(IntentTargetKind.MinnexItem, member, "stack_cover"), null, minnexItemId: member);
    }

    c.Write.Set(IntentKey.Of(IntentTargetKind.MinnexItem, item.Id, "stack_cover"), new JsonObject { ["stackId"] = stackId }, minnexItemId: item.Id);
    c.Label = "Chosen to show its stack";
    c.Write.Queue(IntentWriteKind.StackCover);
  }

  /// <summary>The stack slider level a cover choice is made at: bursts unless the payload names another.</summary>
  private static StackLevel StackLevelOf(IntentCommandContext c)
  {
    var name = c.Payload.OptionalChoice("level", StackLevels.Names.Skip(1).ToArray());
    return name is null ? StackLevel.Bursts : StackLevels.Parse(name)!.Value;
  }

  public static void ClearStackCover(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    c.RequireTargetCount(1, "a stack");
    var members = c.Services.Evidence?.StackMembers(c.Write, c.Targets[0]) ?? Array.Empty<string>();
    if (members.Count == 0)
    {
      throw new IntentValidationException(IntentCommandContext.TargetField(0), $"No stack '{c.Targets[0]}' exists.");
    }

    foreach (var member in members)
    {
      c.Write.Set(IntentKey.Of(IntentTargetKind.MinnexItem, member, "stack_cover"), null, minnexItemId: member);
    }

    c.Label = "The library chooses the photo for its stack again";
    c.Write.Queue(IntentWriteKind.StackCover);
  }

  public static void SetTitle(IntentCommandContext c) => SetText(c, "title", MaxTitleLength);

  public static void SetCaption(IntentCommandContext c) => SetText(c, "caption", MaxCaptionLength);

  public static void AddKeyword(IntentCommandContext c)
  {
    c.Payload.AllowOnly("word");
    var items = c.MinnexItemTargets();
    var word = KeywordWord(c, "word");
    var key = KeywordKey(word);
    var changed = 0;
    foreach (var item in items)
    {
      var fieldKey = IntentKey.Of(IntentTargetKind.MinnexItem, item.Id, "keyword:" + key);
      if (c.Write.ReadNode(fieldKey)?["takenAway"]?.GetValue<bool>() == false)
      {
        continue;
      }

      if (c.Write.Set(fieldKey, new JsonObject { ["word"] = word, ["takenAway"] = false }, minnexItemId: item.Id) is not null)
      {
        changed++;
      }
    }

    c.Label = changed == 1 && items.Count == 1 ? $"Keyword \"{word}\" added" : $"Keyword \"{word}\" added to {IntentCommandContext.Count(changed, "photo", "photos")}";
    c.Write.Queue(IntentWriteKind.Text);
  }

  public static void RemoveKeyword(IntentCommandContext c)
  {
    c.Payload.AllowOnly("word");
    var items = c.MinnexItemTargets();
    var word = KeywordWord(c, "word");
    var key = KeywordKey(word);
    var removed = 0;
    foreach (var item in items)
    {
      var fieldKey = IntentKey.Of(IntentTargetKind.MinnexItem, item.Id, "keyword:" + key);
      if (c.Write.ReadNode(fieldKey)?["takenAway"]?.GetValue<bool>() == false)
      {
        c.Write.Set(fieldKey, null, minnexItemId: item.Id);
        removed++;
      }
    }

    if (removed == 0)
    {
      throw new IntentValidationException(c.Payload.Field("word"), $"No target has the keyword \"{word}\" of its own.");
    }

    c.Label = $"Keyword \"{word}\" removed";
    c.Write.Queue(IntentWriteKind.Text);
  }

  public static void RejectAiKeyword(IntentCommandContext c)
  {
    c.Payload.AllowOnly("label");
    var items = c.MinnexItemTargets();
    var label = KeywordWord(c, "label");
    var key = KeywordKey(label);
    var matched = 0;
    foreach (var item in items)
    {
      var fieldKey = IntentKey.Of(IntentTargetKind.MinnexItem, item.Id, "keyword:" + key);
      if (c.Write.ReadNode(fieldKey)?["takenAway"]?.GetValue<bool>() == true)
      {
        matched++;
        continue;
      }

      if (c.Services.Evidence?.AiLabel(c.Write, item.Id, label) is not { } ai)
      {
        continue;
      }

      var value = new JsonObject { ["word"] = ai.Label, ["takenAway"] = true };
      if (ai.ConceptId is not null)
      {
        value["conceptId"] = ai.ConceptId;
      }

      c.Write.Set(fieldKey, value, minnexItemId: item.Id);
      matched++;
    }

    if (matched == 0)
    {
      throw new IntentValidationException(c.Payload.Field("label"), $"\"{label}\" is not an AI keyword or tag of the targets.");
    }

    c.Label = $"Keyword \"{label}\" taken away";
    c.Write.Queue(IntentWriteKind.Text);
  }

  public static void RestoreAiKeywords(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    var item = c.SingleMinnexItemTarget();
    var command = c.Write.Command("SELECT keyword_key FROM media_keywords WHERE minnex_item_id = $id AND source = 'user' AND removed_by_user = 1 ORDER BY keyword_key;");
    command.Parameters.AddWithValue("$id", item.Id);
    var keys = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        keys.Add(reader.GetString(0));
      }
    }

    foreach (var key in keys)
    {
      c.Write.Set(IntentKey.Of(IntentTargetKind.MinnexItem, item.Id, "keyword:" + key), null, minnexItemId: item.Id);
    }

    c.Label = $"{IntentCommandContext.Count(keys.Count, "keyword", "keywords")} reverted";
    c.Write.Queue(IntentWriteKind.Text);
  }

  public static void Turn(IntentCommandContext c)
  {
    c.Payload.AllowOnly("quarterTurns");
    var items = c.MinnexItemTargets();
    var delta = c.Payload.RequiredInteger("quarterTurns", -1, 1);
    if (delta == 0)
    {
      throw new IntentValidationException(c.Payload.Field("quarterTurns"), "quarterTurns must be 1 (right) or -1 (left).");
    }

    // The turn corrects the pixels of the file copy that shows the minnex item.
    foreach (var item in items)
    {
      var key = IntentKey.Of(IntentTargetKind.FileCopy, item.CanonicalFileCopyId, "quarter_turns");
      var current = c.Write.ReadNode(key)?.GetValue<long>() ?? 0;
      var turns = ((current + delta) % 4 + 4) % 4;
      c.Write.Set(key, turns == 0 ? null : JsonValue.Create(turns), minnexItemId: item.Id);
    }

    c.Label = delta > 0 ? "Turned right" : "Turned left";
    c.Write.Queue(IntentWriteKind.Turn);
  }

  public static void SetSensitivity(IntentCommandContext c)
  {
    c.Payload.AllowOnly("state");
    var items = c.MinnexItemTargets();
    var state = SensitivityStates[c.Payload.RequiredChoice("state", SensitivityStates.Keys.ToArray())];
    var level = IntentSettings.LibraryValue(c.Write, IntentSettings.SensitiveLevel)?.GetValue<string>();
    var changed = c.SetForItems(items, "sensitivity", item =>
    {
      var value = new JsonObject { ["state"] = state };
      if (c.Services.Evidence?.ClassifierState(c.Write, item.Id) is { } classifierState)
      {
        value["classifierState"] = classifierState;
      }

      value["level"] = level;
      return value;
    });
    c.Label = state switch
    {
      "not_sensitive" => "Marked not sensitive",
      _ => "Marked sensitive",
    } + (items.Count == 1 ? string.Empty : $": {IntentCommandContext.Count(changed, "photo", "photos")}");
    c.Write.Queue(IntentWriteKind.Sensitivity);
  }

  public static void ClearSensitivity(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    var items = c.MinnexItemTargets();
    c.SetForItems(items, "sensitivity", (JsonNode?)null);
    c.Label = "The classifier decides again";
    c.Write.Queue(IntentWriteKind.Sensitivity);
  }

  public static void LeaveForNow(IntentCommandContext c)
  {
    c.Payload.AllowOnly("room");
    var items = c.MinnexItemTargets();
    var room = Rooms[c.Payload.RequiredChoice("room", Rooms.Keys.ToArray())];
    var changed = c.SetForItems(items, "deferral:" + room, new JsonObject());
    c.Label = $"{IntentCommandContext.Count(changed, "photo", "photos")} left for now";
    c.Write.Queue(IntentWriteKind.Deferral);
  }

  public static void TakeUpAgain(IntentCommandContext c)
  {
    c.Payload.AllowOnly("room");
    var items = c.MinnexItemTargets();
    var room = Rooms[c.Payload.RequiredChoice("room", Rooms.Keys.ToArray())];
    var changed = c.SetForItems(items, "deferral:" + room, (JsonNode?)null);
    c.Label = $"{IntentCommandContext.Count(changed, "photo", "photos")} taken up again";
    c.Write.Queue(IntentWriteKind.Deferral);
  }

  public static void LeaveOut(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    var items = c.MinnexItemTargets();
    var changed = c.SetForItems(items, "export", new JsonObject());
    c.Label = $"{IntentCommandContext.Count(changed, "photo", "photos")} excluded from library";
    c.Write.Queue(IntentWriteKind.Export);
  }

  public static void KeepIn(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    var items = c.MinnexItemTargets();
    var changed = c.SetForItems(items, "export", (JsonNode?)null);
    c.Label = $"{IntentCommandContext.Count(changed, "photo", "photos")} included in library";
    c.Write.Queue(IntentWriteKind.Export);
  }

  public static void Favorite(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    var items = c.MinnexItemTargets();
    var changed = c.SetForItems(items, "favorite", new JsonObject());
    c.Label = changed == 1 && items.Count == 1
        ? "Added to Favourites"
        : $"{IntentCommandContext.Count(changed, "item", "items")} added to Favourites";
    c.Write.Queue(IntentWriteKind.Favorite);
  }

  public static void Unfavorite(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    var items = c.MinnexItemTargets();
    var changed = c.SetForItems(items, "favorite", (JsonNode?)null);
    c.Label = changed == 1 && items.Count == 1
        ? "Removed from Favourites"
        : $"{IntentCommandContext.Count(changed, "item", "items")} removed from Favourites";
    c.Write.Queue(IntentWriteKind.Favorite);
  }

  /// <summary>
  /// A collage: photos from different times put together in one picture, so its people were not together then, and
  /// one person can be on many of its faces. It does not count for who is with whom. It is no longer "not a collage".
  /// </summary>
  public static void MarkCollage(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    var items = c.MinnexItemTargets();
    c.SetForItems(items, "collage_rejection", (JsonNode?)null);
    var changed = c.SetForItems(items, "collage", new JsonObject());
    c.Label = $"{IntentCommandContext.Count(changed, "photo", "photos")} marked as a collage";
    c.Write.Queue(IntentWriteKind.Collage);
  }

  public static void UnmarkCollage(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    var items = c.MinnexItemTargets();
    var changed = c.SetForItems(items, "collage", (JsonNode?)null);
    c.Label = $"{IntentCommandContext.Count(changed, "photo", "photos")} not a collage any more";
    c.Write.Queue(IntentWriteKind.Collage);
  }

  /// <summary>Not a collage: the photo is not offered as one again, and a collage mark it had is taken away.</summary>
  public static void MarkNotCollage(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    var items = c.MinnexItemTargets();
    c.SetForItems(items, "collage", (JsonNode?)null);
    var changed = c.SetForItems(items, "collage_rejection", new JsonObject());
    c.Label = $"{IntentCommandContext.Count(changed, "photo", "photos")} marked as not a collage";
    c.Write.Queue(IntentWriteKind.Collage);
  }

  /// <summary>Marks photos as scans so they appear in scan filters and in Tidy -> Scans.</summary>
  public static void MarkScan(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    var items = c.MinnexItemTargets();
    c.SetForItems(items, "scan_rejection", (JsonNode?)null);
    var changed = c.SetForItems(items, "scan", new JsonObject());
    var count = changed > 0 ? changed : items.Count;
    c.Label = count == 1
        ? "1 photo marked as a scan"
        : $"{IntentCommandContext.Count(count, "photo", "photos")} marked as scans";
    c.Write.Queue(IntentWriteKind.Scan);
  }

  /// <summary>Marks photos as not scans, overriding automatic scanner detection.</summary>
  public static void MarkNotScan(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    var items = c.MinnexItemTargets();
    c.SetForItems(items, "scan", (JsonNode?)null);
    var changed = c.SetForItems(items, "scan_rejection", new JsonObject());
    var count = changed > 0 ? changed : items.Count;
    c.Label = count == 1
        ? "1 photo marked as not a scan"
        : $"{IntentCommandContext.Count(count, "photo", "photos")} marked as not scans";
    c.Write.Queue(IntentWriteKind.Scan);
  }

  /// <summary>Clears manual scan marks and rejections so automatic scanner detection decides again.</summary>
  public static void UnmarkScan(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    var items = c.MinnexItemTargets();
    c.SetForItems(items, "scan", (JsonNode?)null);
    c.SetForItems(items, "scan_rejection", (JsonNode?)null);
    c.Label = "Reset scan status to automatic";
    c.Write.Queue(IntentWriteKind.Scan);
  }

  /// <summary>The key of a keyword: trimmed, lower case. Keywords that differ only in letter case are one keyword.</summary>
  public static string KeywordKey(string word) => word.Trim().ToLowerInvariant();

  /// <summary>A rough date from an age in months and the person's birth value (scans 3.6).</summary>
  public static JsonObject RoughDateFromAge(string born, int months)
  {
    if (!IntentText.TryParseLifeDate(born, out var birthYear, out var birthDate))
    {
      throw new InvalidOperationException($"'{born}' is not a birth value.");
    }

    var value = new JsonObject { ["kind"] = "rough" };
    if (birthDate is { } date)
    {
      // Add the age to the birth date, with the day capped at 28.
      var then = new DateOnly(date.Year, date.Month, Math.Min(date.Day, 28)).AddMonths(months);
      if (months < 24)
      {
        value["precision"] = "month";
        value["year"] = then.Year;
        value["month"] = then.Month;
      }
      else
      {
        value["precision"] = "about";
        value["year"] = then.Year;
      }
    }
    else if (months < 24)
    {
      // A birth year alone: the window from January to December of that year, moved by the age.
      var first = new DateOnly(birthYear, 1, 1).AddMonths(months);
      var last = new DateOnly(birthYear, 12, 1).AddMonths(months);
      if (first.Year == last.Year)
      {
        value["precision"] = "year";
        value["year"] = first.Year;
      }
      else
      {
        value["precision"] = "range";
        value["yearFrom"] = first.Year;
        value["yearTo"] = last.Year;
      }
    }
    else
    {
      value["precision"] = "about";
      value["year"] = new DateOnly(birthYear, 7, 1).AddMonths(months).Year;
    }

    value["how"] = "by_age";
    return value;
  }

  private static JsonObject RoughDateFromAge(IntentCommandContext c)
  {
    var age = c.Payload.OptionalObject("age") ?? throw new IntentValidationException(c.Payload.Field("age"), "An age answer needs age { personId, months }.");
    age.AllowOnly("personId", "months");
    var personId = c.Person(age.RequiredString("personId"), age.Field("personId"), allowRemoved: false);
    var months = (int)age.RequiredInteger("months", 0, 110 * 12);
    var born = c.EntityField(IntentTargetKind.Person, personId, "born")?.GetValue<string>()
        ?? throw new IntentValidationException(age.Field("personId"), "An age needs the person's birth year or date.");
    var value = RoughDateFromAge(born, months);
    var lastYear = value["yearTo"]?.GetValue<int>() ?? value["year"]!.GetValue<int>();
    if (lastYear > c.Write.NowValue.Year)
    {
      throw new IntentValidationException(age.Field("months"), "That age is reached after today.");
    }

    value["agePersonId"] = personId;
    value["ageMonths"] = months;
    value["ageBirthValue"] = born;
    return value;
  }

  private static JsonObject RoughDate(IntentCommandContext c)
  {
    var precision = c.Payload.RequiredChoice("precision", Precisions);
    var currentYear = c.Write.NowValue.Year;
    var allowed = precision switch
    {
      "month" => new[] { "year", "month" },
      "season" => new[] { "year", "season" },
      "range" => new[] { "fromYear", "toYear" },
      _ => new[] { "year" },
    };
    if (new[] { "year", "month", "season", "fromYear", "toYear" }.FirstOrDefault(name => c.Payload.Has(name) && !allowed.Contains(name)) is { } extra)
    {
      throw new IntentValidationException(c.Payload.Field(extra), $"A rough date of precision {precision} has no {extra}.");
    }

    var value = new JsonObject { ["kind"] = "rough", ["precision"] = precision };
    if (precision == "range")
    {
      var from = c.Payload.RequiredInteger("fromYear", FirstRoughYear, currentYear);
      var to = c.Payload.RequiredInteger("toYear", FirstRoughYear, currentYear);
      // A range with its years reversed is stored in order.
      value["yearFrom"] = Math.Min(from, to);
      value["yearTo"] = Math.Max(from, to);
      return value;
    }

    value["year"] = c.Payload.RequiredInteger("year", FirstRoughYear, currentYear);
    if (precision == "month")
    {
      value["month"] = c.Payload.RequiredInteger("month", 1, 12);
    }
    else if (precision == "season")
    {
      value["season"] = c.Payload.RequiredChoice("season", Seasons);
    }

    return value;
  }

  private static void MoveCaptureTimes(IntentCommandContext c, IReadOnlyList<IntentMinnexItem> items)
  {
    if (c.Payload.Has("from") || c.Payload.Has("why"))
    {
      throw new IntentValidationException(c.Payload.Field(c.Payload.Has("from") ? "from" : "why"), "Moving times takes only shiftMinutes.");
    }

    var minutes = c.Payload.RequiredInteger("shiftMinutes", -100L * 366 * 24 * 60, 100L * 366 * 24 * 60);
    if (minutes == 0)
    {
      throw new IntentValidationException(c.Payload.Field("shiftMinutes"), "shiftMinutes must not be 0.");
    }

    var moved = 0;
    for (var index = 0; index < items.Count; index++)
    {
      var item = items[index];
      if (CurrentTimeOfDay(c, item.Id) is not { } current)
      {
        // A date only, a rough date or no time: nothing to move, it stays as it is.
        continue;
      }

      var shifted = current.AddMinutes(minutes);
      RequireCaptureRange(c, IntentCommandContext.TargetField(index), shifted);
      var value = new JsonObject
      {
        ["kind"] = "datetime",
        ["localDateTime"] = IntentText.FormatLocalDateTime(shifted),
        ["how"] = "moved_by",
        ["movedByMinutes"] = minutes,
      };
      if (c.Write.Set(IntentKey.Of(IntentTargetKind.MinnexItem, item.Id, "capture_time"), value, minnexItemId: item.Id) is not null)
      {
        moved++;
      }
    }

    c.Action = "time.move_by";
    c.Label = $"{IntentCommandContext.Count(moved, "photo", "photos")} moved by {Math.Abs(minutes).ToString(CultureInfo.InvariantCulture)} minutes";
    c.Write.Queue(IntentWriteKind.CaptureTime);
  }

  /// <summary>The time of day an item has now: the user's time, else the effective time when it has a time of day.</summary>
  private static DateTime? CurrentTimeOfDay(IntentCommandContext c, string minnexItemId)
  {
    var intent = c.Write.ReadNode(IntentKey.Of(IntentTargetKind.MinnexItem, minnexItemId, "capture_time"));
    if (intent is not null)
    {
      return intent["kind"]?.GetValue<string>() == "datetime" && IntentText.TryParseLocalDateTime(intent["localDateTime"]!.GetValue<string>(), out var own)
          ? own
          : null;
    }

    return c.Services.Evidence?.CaptureTime(c.Write, minnexItemId) is { HasTimeOfDay: true } effective
           && IntentText.TryParseLocalDateTime(effective.LocalDateTime, out var value)
        ? value
        : null;
  }

  private static DateTime CaptureDateTime(IntentCommandContext c, string name)
  {
    var text = c.Payload.RequiredString(name);
    if (!IntentText.TryParseLocalDateTime(text, out var value))
    {
      throw new IntentValidationException(c.Payload.Field(name), $"{name} must be a local date and time to the second, YYYY-MM-DDTHH:MM:SS.");
    }

    RequireCaptureRange(c, c.Payload.Field(name), value);
    return value;
  }

  /// <summary>A capture time lies from 1826 to one day after today.</summary>
  private static void RequireCaptureRange(IntentCommandContext c, string field, DateTime value)
  {
    if (value.Year < FirstCaptureYear || value.Date > c.Write.NowValue.UtcDateTime.Date.AddDays(1))
    {
      throw new IntentValidationException(field, $"A capture time lies from {FirstCaptureYear.ToString(CultureInfo.InvariantCulture)} to tomorrow.");
    }
  }

  private static void SetText(IntentCommandContext c, string field, int maxLength)
  {
    c.Payload.AllowOnly("text");
    var items = c.MinnexItemTargets();
    if (!c.Payload.Has("text"))
    {
      throw new IntentValidationException(c.Payload.Field("text"), "text is required: the text, an empty text to clear, or null to revert to the text from the files.");
    }

    var text = c.Payload.OptionalString("text", maxLength);
    c.SetForItems(items, field, text is null ? null : new JsonObject { ["text"] = text });
    var name = field == "title" ? "Title" : "Caption";
    c.Label = text is null ? $"{name} from the files again" : text.Length == 0 ? $"{name} cleared" : $"{name} written";
    c.Write.Queue(IntentWriteKind.Text);
  }

  private static string KeywordWord(IntentCommandContext c, string name)
  {
    var word = c.Payload.RequiredString(name, MaxKeywordLength);
    return word.Length > 0 ? word : throw new IntentValidationException(c.Payload.Field(name), $"{name} must not be empty.");
  }
}
