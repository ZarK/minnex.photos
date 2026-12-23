using System.Globalization;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

/// <summary>One line of a history: an intent change or an identity event.</summary>
/// <param name="Kind"><c>intent</c> or <c>identity</c>.</param>
/// <param name="Id">The log id of an intent change, or the id of an identity event.</param>
/// <param name="CanPutBack">True on the newest change of each field, which Put back reverts.</param>
/// <param name="Reverted">True when a later Put back or Undo reverted this change.</param>
internal sealed record IntentHistoryEntry(
    string Kind,
    string Id,
    string At,
    string Text,
    string? Action = null,
    string? Command = null,
    string? Surface = null,
    string? Actor = null,
    string? ChangeSetId = null,
    string? Group = null,
    string? TargetKind = null,
    string? TargetId = null,
    string? TargetId2 = null,
    string? Field = null,
    JsonNode? Before = null,
    JsonNode? After = null,
    bool CanPutBack = false,
    bool Reverted = false);

internal sealed record IntentHistoryPage(int Total, IReadOnlyList<IntentHistoryEntry> Entries);

/// <summary>
/// The histories of minnex items, persons and library settings: intent changes and identity
/// events, newest first, each with a readable line and whether Put back is offered. History is
/// information: it never creates a prompt, a queue or a suggestion.
/// </summary>
internal static class IntentHistory
{
  private static readonly string ChangeJoin = $"""
      SELECT {IntentWriteContext.ChangeColumnsOf("c")}, s.command, s.action, s.surface, s.group_id, s.created_at
      FROM intent_changes AS c
      JOIN intent_change_sets AS s ON s.id = c.change_set_id
      """;

  public static IntentHistoryPage MinnexItem(IntentSqlContext ctx, IntentServices services, string minnexItemId, int offset, int limit)
  {
    var id = services.Targets.FindMinnexItem(ctx, minnexItemId)?.Id ?? minnexItemId;
    var take = offset + limit;
    var intent = Changes(ctx, services, $"{ChangeJoin} WHERE c.minnex_item_id = $id ORDER BY c.rowid DESC LIMIT $take;", id, take, putBackItem: id);
    var intentTotal = Count(ctx, "SELECT COUNT(*) FROM intent_changes WHERE minnex_item_id = $id;", id);
    var events = services.Events?.Newest(ctx, id, take) ?? Array.Empty<IntentIdentityEvent>();
    var eventTotal = services.Events?.Count(ctx, id) ?? 0;
    var merged = intent
        .Concat(events.Select(item => new IntentHistoryEntry("identity", item.Id, item.At, item.Text, TargetKind: IntentTargetKind.MinnexItem, TargetId: id)))
        .OrderByDescending(entry => entry.At, StringComparer.Ordinal)
        .Skip(offset)
        .Take(limit)
        .ToArray();
    return new IntentHistoryPage(intentTotal + eventTotal, merged);
  }

  public static IntentHistoryPage Person(IntentSqlContext ctx, IntentServices services, string personId, int offset, int limit)
  {
    const string where = """
         WHERE c.rowid IN (
               SELECT rowid FROM intent_changes WHERE person_id = $id
               UNION SELECT rowid FROM intent_changes WHERE target_kind = 'person_pair' AND target_id = $id
               UNION SELECT rowid FROM intent_changes WHERE target_kind = 'person_pair' AND target_id2 = $id)
        """;
    var entries = Changes(ctx, services, $"{ChangeJoin}{where} ORDER BY c.rowid DESC LIMIT $take OFFSET $skip;", personId, limit, putBackItem: null, offset);
    var total = Count(ctx, """
        SELECT COUNT(*) FROM (
               SELECT rowid FROM intent_changes WHERE person_id = $id
               UNION SELECT rowid FROM intent_changes WHERE target_kind = 'person_pair' AND target_id = $id
               UNION SELECT rowid FROM intent_changes WHERE target_kind = 'person_pair' AND target_id2 = $id);
        """, personId);
    return new IntentHistoryPage(total, entries);
  }

  public static IntentHistoryPage Settings(IntentSqlContext ctx, IntentServices services, int offset, int limit)
  {
    var entries = Changes(ctx, services, $"{ChangeJoin} WHERE c.target_kind = 'library_setting' ORDER BY c.rowid DESC LIMIT $take OFFSET $skip;", id: null, limit, putBackItem: null, offset);
    var total = Count(ctx, "SELECT COUNT(*) FROM intent_changes WHERE target_kind = 'library_setting';", id: null);
    return new IntentHistoryPage(total, entries);
  }

  /// <summary>
  /// The user intent of a minnex item now, with its provenance: every key with a user value, the
  /// change that set it (who, when, where, why) and the change a Put back reverts; the intent of
  /// its file copies; and the fixed albums it is in.
  /// </summary>
  public static JsonObject MinnexItemIntent(IntentSqlContext ctx, IntentServices services, string minnexItemId)
  {
    var id = services.Targets.FindMinnexItem(ctx, minnexItemId)?.Id ?? minnexItemId;
    var values = new JsonObject();
    foreach (var key in IntentCarry.MinnexItemKeys(ctx, id))
    {
      values[key.Field] = Record(ctx, key);
    }

    var fileCopies = new JsonObject();
    foreach (var copy in services.Targets.FileCopiesOf(ctx, id))
    {
      var copyValues = new JsonObject();
      foreach (var field in new[] { "set_aside", "quarter_turns", "marked_edit" })
      {
        if (Record(ctx, IntentKey.Of(IntentTargetKind.FileCopy, copy.Id, field)) is { } record)
        {
          copyValues[field] = record;
        }
      }

      if (copyValues.Count > 0)
      {
        fileCopies[copy.Id] = copyValues;
      }
    }

    return new JsonObject
    {
      ["minnexItemId"] = id,
      ["values"] = values,
      ["fileCopies"] = fileCopies,
      ["albums"] = new JsonArray(IntentCarry.AlbumsOf(ctx, id).Select(album => (JsonNode?)album.AlbumId).ToArray()),
    };
  }

  /// <summary>A key's value with the change that set it, or null when it has no user value.</summary>
  private static JsonObject? Record(IntentSqlContext ctx, IntentKey key)
  {
    var value = IntentStoreRegistry.For(key).Read(ctx, key);
    if (value is null)
    {
      return null;
    }

    var record = new JsonObject { ["value"] = JsonNode.Parse(value) };
    if (IntentWriteContext.SetterOf(ctx, key) is { } setter)
    {
      var command = ctx.Command("""
          SELECT c.actor, s.created_at, s.surface, s.action, c.reason
          FROM intent_changes AS c JOIN intent_change_sets AS s ON s.id = c.change_set_id
          WHERE c.id = $id;
          """);
      command.Parameters.AddWithValue("$id", setter);
      using var reader = command.ExecuteReader();
      if (reader.Read())
      {
        record["setBy"] = new JsonObject
        {
          ["logId"] = setter,
          ["actor"] = reader.GetString(0),
          ["at"] = reader.GetString(1),
          ["surface"] = reader.GetString(2),
          ["action"] = reader.GetString(3),
          ["reason"] = reader.IsDBNull(4) ? null : JsonNode.Parse(reader.GetString(4)),
        };
      }
    }

    var newest = ctx.Command("""
        SELECT id FROM intent_changes
        WHERE target_kind = $kind AND target_id = $id AND field = $field AND target_id2 IS $id2
        ORDER BY rowid DESC LIMIT 1;
        """);
    newest.Parameters.AddWithValue("$kind", key.TargetKind);
    newest.Parameters.AddWithValue("$id", key.TargetId);
    newest.Parameters.AddWithValue("$field", key.Field);
    newest.Parameters.AddWithValue("$id2", (object?)key.TargetId2 ?? DBNull.Value);
    record["putBackLogId"] = newest.ExecuteScalar() as string;
    return record;
  }

  /// <summary>The line a change shows in a history, for example "Date set to Sat 12 Jul 2014, 14:32".</summary>
  public static string Line(IntentSqlContext ctx, IntentServices services, IntentChangeRow change)
  {
    var before = IntentJson.Parse(change.Before);
    var after = IntentJson.Parse(change.After);
    var key = change.Key;
    if (key is { TargetKind: IntentTargetKind.FileCopyPair, FieldName: "decision" }
        && (before?["decision"]?.GetValue<string>() == "same_photo" || after?["decision"]?.GetValue<string>() == "same_photo"))
    {
      return PairLine(ctx, services, change, before, after);
    }

    if (change.RevertsChangeId is not null)
    {
      var command = ctx.Command($"SELECT {IntentWriteContext.SelectChanges} FROM intent_changes WHERE id = $id;");
      command.Parameters.AddWithValue("$id", change.RevertsChangeId);
      IntentChangeRow? reverted;
      using (var reader = command.ExecuteReader())
      {
        reverted = reader.Read() ? IntentWriteContext.ReadChange(reader) : null;
      }

      return reverted is null ? "Reverted" : $"Reverted: {Line(ctx, services, reverted)}";
    }

    return (key.TargetKind, key.FieldName) switch
    {
      (IntentTargetKind.MinnexItem, "capture_time") => after is null ? "Date from the files again" : after["kind"]?.GetValue<string>() == "date_kept" ? "Only the date kept" : $"Date set to {CaptureTimeText(after)}",
      (IntentTargetKind.MinnexItem, "time_rejection") => after is null ? "Time from a look-alike copy allowed again" : "Time from a look-alike copy removed",
      (IntentTargetKind.MinnexItem, "place") => after is null ? "Place from the files again" : $"Place set to {PlaceText(ctx, services, after)}",
      (IntentTargetKind.MinnexItem, "place_rejection") => after is null ? "Inferred place allowed again" : $"Place removed: {InferredSourceText(after["source"]?.GetValue<string>())}",
      (IntentTargetKind.MinnexItem, IntentRouteCommands.PlacementField) => after is null ? "Placed from the workout route again"
          : IntentJson.Parse(change.Reason)?["kind"]?.GetValue<string>() == IntentRouteCommands.KeptReason ? "Kept where the workout route puts it"
          : "Moved along the workout route",
      (IntentTargetKind.MinnexItem, IntentRouteCommands.ExclusionField) => after is null ? "Brought back to the workout" : "Not from this workout",
      (IntentTargetKind.MinnexItem, "title") => TextLine("Title", after),
      (IntentTargetKind.MinnexItem, "caption") => TextLine("Caption", after),
      (IntentTargetKind.MinnexItem, "keyword") => KeywordLine(before, after),
      (IntentTargetKind.MinnexItem, "sensitivity") => after?["state"]?.GetValue<string>() switch
      {
        "not_sensitive" => "Marked not sensitive",
        "sensitive" => "Marked sensitive",
        _ => "The classifier decides again",
      },
      (IntentTargetKind.MinnexItem, "export") => after is null ? "Included in library" : "Excluded from library",
      (IntentTargetKind.MinnexItem, "collage") => after is null ? "Not a collage any more" : "Marked as a collage",
      (IntentTargetKind.MinnexItem, "collage_rejection") => after is null ? "Can be offered as a collage again" : "Marked as not a collage",
      (IntentTargetKind.MinnexItem, "scan") => after is null ? "Scan mark removed" : "Marked as a scan",
      (IntentTargetKind.MinnexItem, "scan_rejection") => after is null ? "Automatic scan detection restored" : "Marked as not a scan",
      (IntentTargetKind.MinnexItem, "deferral") => after is null ? "Taken up again" : key.FieldElement == "where" ? "Left for now: place" : "Left for now: time",
      (IntentTargetKind.MinnexItem, "stack_cover") => after is null ? "The library chooses the photo for its stack again" : "Chosen to show its stack",
      (IntentTargetKind.MinnexItem, "canonical_copy") => after is null ? "The library chooses the file that shows it again" : $"Shown from {FileName(ctx, services, after["fileCopyId"]?.GetValue<string>())}",
      (IntentTargetKind.FileCopy, "set_aside") => $"{FileName(ctx, services, key.TargetId)} {(after is null ? "used again" : "set aside")}",
      (IntentTargetKind.FileCopy, "quarter_turns") => TurnLine(before, after),
      (IntentTargetKind.FileCopy, "marked_edit") => $"{FileName(ctx, services, key.TargetId)} {(after is null ? "no longer marked as an edit" : "marked as an edit")}",
      (IntentTargetKind.FileCopyPair, "decision") => PairLine(ctx, services, change, before, after),
      (IntentTargetKind.Album, "item") => $"{(after is null ? "Taken out of" : "Added to")} album “{IntentAlbumCommands.AlbumName(ctx, key.TargetId) ?? "an album"}”",
      (IntentTargetKind.Album, _) => AlbumLine("Album", ctx, key, before, after),
      (IntentTargetKind.AlbumFolder, _) => AlbumLine("Folder", ctx, key, before, after),
      (IntentTargetKind.Derivative, "state") => after?.GetValue<string>() == "active" ? (before is null ? "Edited version saved" : "Edited version reverted") : "Edited version removed",
      (IntentTargetKind.Derivative, "item") => "Edited version kept with the photo it was merged into",
      (IntentTargetKind.Derivative, _) => "Edited version changed",
      (IntentTargetKind.Person, _) => PersonLine(ctx, key, before, after),
      (IntentTargetKind.Face or IntentTargetKind.FacePair, _) => IntentFaceCommands.HistoryLine(ctx, key, after)!,
      (IntentTargetKind.PersonPair, "link") => after is null
          ? "Relationship removed"
          : $"{Name(ctx, after["a"]?.GetValue<string>())} is {Name(ctx, after["b"]?.GetValue<string>())}’s {IntentPeopleCommands.KindWord(after["kind"]!.GetValue<string>())}",
      (IntentTargetKind.PersonPair, "link_rejection") => after is null ? "Relationship suggestion can be offered again" : "Relationship suggestion not offered again",
      (IntentTargetKind.PersonPair, "not_same") => after is null ? "Same-person suggestion can be offered again" : "Same-person suggestion not offered again",
      (IntentTargetKind.PersonDate, _) => after is null ? "Date removed" : $"Date added: {DateKindText(after["kind"]?.GetValue<string>())} {DayText(after["date"]?.GetValue<string>())}",
      (IntentTargetKind.Home, "member") => after is null ? $"{Name(ctx, key.TargetId2)} taken off a home" : $"{Name(ctx, key.TargetId2)} lived at a home too",
      (IntentTargetKind.Home, "member_rejection") => after is null ? "Home suggestion can be offered again" : "Home suggestion not offered again",
      (IntentTargetKind.Home, "state") => after?.GetValue<string>() == "active" ? (before is null ? "Place added" : "Place restored") : "Place removed",
      (IntentTargetKind.Home, _) => "Place changed",
      (IntentTargetKind.HomeStay, "state") => after?.GetValue<string>() == "active" ? (before is null ? "Stay added" : "Stay restored") : "Stay removed",
      (IntentTargetKind.HomeStay, _) => "Stay changed",
      (IntentTargetKind.Workplace, "state") => after?.GetValue<string>() == "active" ? "Workplace added" : "Workplace removed",
      (IntentTargetKind.Workplace, _) => "Workplace changed",
      (IntentTargetKind.WorkplaceSite, "state") => after?.GetValue<string>() == "active" ? "Workplace place added" : "Workplace place removed",
      (IntentTargetKind.WorkplaceSite, _) => "Workplace place changed",
      (IntentTargetKind.WorkplaceStint, "state") => after?.GetValue<string>() == "active" ? "Work period added" : "Taken off that workplace",
      (IntentTargetKind.WorkplaceStint, _) => "Work period changed",
      (IntentTargetKind.UserPlace, "state") => after?.GetValue<string>() == "active" ? "Place added" : "Place removed",
      (IntentTargetKind.UserPlace, _) => "Place changed",
      (IntentTargetKind.RecurringPlaceDismissal, _) => after is null ? "Place offered again" : "Place set aside",
      (IntentTargetKind.LibrarySetting, _) => IntentSettings.Line(key.TargetId, after),
      _ => $"{key.TargetKind} {key.Field} changed",
    };
  }

  /// <summary>A capture time as the history and notices show it: "Sat 12 Jul 2014, 14:32", "Sat 12 Jul 2014" or "Summer 1987".</summary>
  public static string CaptureTimeText(JsonNode value)
  {
    switch (value["kind"]?.GetValue<string>())
    {
      case "datetime" when IntentText.TryParseLocalDateTime(value["localDateTime"]!.GetValue<string>(), out var at):
        return at.ToString("ddd d MMM yyyy, HH:mm", CultureInfo.InvariantCulture);
      case "date":
        return DayText(value["date"]?.GetValue<string>());
      case "rough":
        return RoughText(value);
      default:
        return "only the date";
    }
  }

  /// <summary>The short label of a rough date: "July 1987", "Summer 1987", "1987", "1985–1989" or "Around 1987".</summary>
  public static string RoughText(JsonNode value)
  {
    var year = value["year"]?.GetValue<int>().ToString(CultureInfo.InvariantCulture);
    return value["precision"]?.GetValue<string>() switch
    {
      "month" => $"{CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(value["month"]!.GetValue<int>())} {year}",
      "season" => $"{Capital(value["season"]!.GetValue<string>())} {year}",
      "range" => $"{value["yearFrom"]!.GetValue<int>().ToString(CultureInfo.InvariantCulture)}–{value["yearTo"]!.GetValue<int>().ToString(CultureInfo.InvariantCulture)}",
      "about" => $"Around {year}",
      _ => year ?? string.Empty,
    };
  }

  private static IReadOnlyList<IntentHistoryEntry> Changes(IntentSqlContext ctx, IntentServices services, string sql, string? id, int take, string? putBackItem, int skip = 0)
  {
    var command = ctx.Command(sql);
    if (id is not null)
    {
      command.Parameters.AddWithValue("$id", id);
    }

    command.Parameters.AddWithValue("$take", take);
    if (sql.Contains("$skip", StringComparison.Ordinal))
    {
      command.Parameters.AddWithValue("$skip", skip);
    }

    var rows = new List<(IntentChangeRow Change, string Command, string Action, string Surface, string Group, string At)>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        rows.Add((IntentWriteContext.ReadChange(reader), reader.GetString(17), reader.GetString(18), reader.GetString(19), reader.GetString(20), reader.GetString(21)));
      }
    }

    return rows.Select(row => new IntentHistoryEntry(
        "intent",
        row.Change.Id,
        row.At,
        Line(ctx, services, row.Change),
        row.Action,
        row.Command,
        row.Surface,
        row.Change.Actor,
        row.Change.ChangeSetId,
        row.Group,
        row.Change.Key.TargetKind,
        row.Change.Key.TargetId,
        row.Change.Key.TargetId2,
        row.Change.Key.Field,
        IntentJson.Parse(row.Change.Before),
        IntentJson.Parse(row.Change.After),
        CanPutBack(ctx, row.Change, putBackItem),
        row.Change.RevertedByChangeId is not null)).ToArray();
  }

  /// <summary>
  /// Put back is offered on the newest change of each field only, so an older entry never
  /// overwrites a newer change. On a minnex item's history it is offered for keys of that item,
  /// not for keys of an item that was merged into it.
  /// </summary>
  private static bool CanPutBack(IntentSqlContext ctx, IntentChangeRow change, string? minnexItemId)
  {
    if (minnexItemId is not null && change.Key.TargetKind == IntentTargetKind.MinnexItem && change.Key.TargetId != minnexItemId)
    {
      return false;
    }

    var command = ctx.Command("""
        SELECT id FROM intent_changes
        WHERE target_kind = $kind AND target_id = $id AND field = $field AND target_id2 IS $id2
        ORDER BY rowid DESC LIMIT 1;
        """);
    command.Parameters.AddWithValue("$kind", change.Key.TargetKind);
    command.Parameters.AddWithValue("$id", change.Key.TargetId);
    command.Parameters.AddWithValue("$field", change.Key.Field);
    command.Parameters.AddWithValue("$id2", (object?)change.Key.TargetId2 ?? DBNull.Value);
    return command.ExecuteScalar() as string == change.Id;
  }

  private static int Count(IntentSqlContext ctx, string sql, string? id)
  {
    var command = ctx.Command(sql);
    if (id is not null)
    {
      command.Parameters.AddWithValue("$id", id);
    }

    return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
  }

  private static string TextLine(string name, JsonNode? after)
  {
    if (after is null)
    {
      return $"{name} from the files again";
    }

    var text = after["text"]?.GetValue<string>() ?? string.Empty;
    return text.Length == 0 ? $"{name} cleared" : $"{name} written: “{(text.Length > 40 ? text[..40] + "…" : text)}”";
  }

  private static string KeywordLine(JsonNode? before, JsonNode? after)
  {
    if (after is not null)
    {
      var word = after["word"]?.GetValue<string>();
      return after["takenAway"]?.GetValue<bool>() == true ? $"Keyword “{word}” taken away" : $"Keyword “{word}” added";
    }

    var old = before?["word"]?.GetValue<string>();
    return before?["takenAway"]?.GetValue<bool>() == true ? $"Keyword “{old}” reverted" : $"Keyword “{old}” removed";
  }

  private static string TurnLine(JsonNode? before, JsonNode? after)
  {
    var from = before?.GetValue<long>() ?? 0;
    var to = after?.GetValue<long>() ?? 0;
    return (((to - from) % 4 + 4) % 4) switch
    {
      1 => "Turned right",
      3 => "Turned left",
      _ => "Turned over",
    };
  }

  private static string PairLine(IntentSqlContext ctx, IntentServices services, IntentChangeRow change, JsonNode? before, JsonNode? after)
  {
    // Pick the other file copy of the pair relative to the minnex item (or non-canonical copy when both share the item).
    string? copyId;
    if (change.MinnexItemId is { } itemId)
    {
      var first = services.Targets.FindFileCopy(ctx, change.Key.TargetId);
      var second = services.Targets.FindFileCopy(ctx, change.Key.TargetId2 ?? string.Empty);
      if (first?.MinnexItemId == itemId && second?.MinnexItemId == itemId)
      {
        var canonical = services.Targets.FindMinnexItem(ctx, itemId)?.CanonicalFileCopyId;
        copyId = canonical == change.Key.TargetId2 ? change.Key.TargetId : change.Key.TargetId2;
      }
      else
      {
        copyId = first?.MinnexItemId == itemId ? change.Key.TargetId2 : change.Key.TargetId;
      }
    }
    else
    {
      copyId = change.Key.TargetId;
    }

    var file = FileName(ctx, services, copyId);
    var afterDecision = after?["decision"]?.GetValue<string>();
    var beforeDecision = before?["decision"]?.GetValue<string>();
    if (afterDecision == "same_photo")
    {
      return $"{file} is the same photo";
    }

    if (beforeDecision == "same_photo" && (after is null || change.RevertsChangeId is not null))
    {
      return $"Revert: {file} is not joined";
    }

    var line = $"{file} is not this photo";
    return after is null ? $"Reverted: {line}" : line;
  }

  private static string AlbumLine(string noun, IntentSqlContext ctx, IntentKey key, JsonNode? before, JsonNode? after)
  {
    var name = key.TargetKind == IntentTargetKind.Album ? IntentAlbumCommands.AlbumName(ctx, key.TargetId) : null;
    var named = name is null ? noun : $"{noun} “{name}”";
    return key.Field switch
    {
      "state" when after?.GetValue<string>() == "active" => before is null ? $"{named} created" : $"{named} restored",
      "state" => $"{named} deleted",
      "name" => $"{noun} renamed to “{after?.GetValue<string>()}”",
      "folder" or "parent" => $"{named} moved",
      "position" => $"{named} moved",
      "query" or "distance" => $"{named} updated",
      _ => $"{named} changed",
    };
  }

  private static string PersonLine(IntentSqlContext ctx, IntentKey key, JsonNode? before, JsonNode? after) => key.FieldName switch
  {
    "name" => after is null ? "Name removed" : $"Name set to {after.GetValue<string>()}",
    "born" => after is null ? "Birth date removed" : $"Born {LifeText(after.GetValue<string>())}",
    "died" => after is null ? "Death date removed" : $"Died {LifeText(after.GetValue<string>())}",
    "sex" => after?.GetValue<string>() switch { "f" => "Called she", "m" => "Called he", _ => "Called neither she nor he" },
    "favourite" => after is null ? "No longer a favourite" : "Marked as a favourite",
    "hidden" => after?.GetValue<bool>() == true ? "Photos hidden" : "Photos shown again",
    "state" => after?.GetValue<string>() switch
    {
      "active" when before is null => "Person added",
      "active" => "Person restored",
      "removed" => "Person removed",
      _ => "Person taken away again",
    },
    "merged_into" => after is null ? "No longer merged" : $"Merged into {Name(ctx, after.GetValue<string>())}",
    "contact" => after is null ? "No longer linked to a contact" : "Linked to a contact",
    "portrait" => after is null ? "Portrait chosen by the library" : "Portrait chosen",
    "kind" => after is null ? "Marked as a person" : "Marked as a pet",
    "species" => after is null ? "Species removed" : $"Species set to {PetSpecies.Label(after.GetValue<string>())}",
    "cover" => after is null ? "Cover chosen by the library" : "Cover chosen",
    "photo" => after is null ? "Photo taken out" : "Photo added",
    "alias" => after is null ? $"Also called “{before?["alias"]?.GetValue<string>()}” removed" : $"Also called “{after["alias"]?.GetValue<string>()}”",
    "circle" => after is null ? $"Taken out of the circle {before?["circle"]?.GetValue<string>()}" : $"In the circle {after["circle"]?.GetValue<string>()}",
    "offer_rejection" when key.FieldElement.StartsWith(ContactCards.OfferPrefix, StringComparison.Ordinal) =>
        after is null ? "Contact card suggestion can be offered again" : "Contact card suggestion not offered again",
    "offer_rejection" => after is null ? "Circle suggestion can be offered again" : "Circle suggestion not offered again",
    _ => "Person changed",
  };

  private static string PlaceText(IntentSqlContext ctx, IntentServices services, JsonNode value)
  {
    if (value["userPlaceId"]?.GetValue<string>() is { } userPlaceId)
    {
      var command = ctx.Command("SELECT name FROM user_places WHERE id = $id;");
      command.Parameters.AddWithValue("$id", userPlaceId);
      if (command.ExecuteScalar() is string name)
      {
        return name;
      }
    }

    if (value["placeId"]?.GetValue<string>() is { } placeId && services.Evidence?.PlaceName(ctx, placeId) is { } placeName)
    {
      return placeName;
    }

    return value["address"]?.GetValue<string>() ?? "a spot on the map";
  }

  private static string FileName(IntentSqlContext ctx, IntentServices services, string? fileCopyId) =>
      fileCopyId is null ? "a file" : services.Targets.FindFileCopy(ctx, fileCopyId)?.FileName ?? "a file";

  private static string Name(IntentSqlContext ctx, string? personId) =>
      personId is null ? "Someone" : IntentPeopleCommands.PersonName(ctx, personId) ?? "Someone";

  private static string InferredSourceText(string? source) => source switch
  {
    "route" => "from the workout route at its time",
    "copy" => "from a copy of this photo with GPS",
    "timeline" => "from your location history at its time",
    "visit" => "from where you were then (visit timeline)",
    "nearby" => "from a photo with GPS taken minutes apart",
    "coarse_timeline" => "roughly from your location history",
    _ => "an inferred place",
  };

  private static string DateKindText(string? kind) => kind switch
  {
    "anniversary" => "anniversary",
    "memorial" => "memorial",
    "met" => "first met",
    _ => "day",
  };

  private static string DayText(string? date) =>
      date is not null && IntentText.TryParseDate(date, out var day) ? day.ToString("ddd d MMM yyyy", CultureInfo.InvariantCulture) : date ?? string.Empty;

  private static string LifeText(string value) =>
      value.Length == 4 ? value : IntentText.TryParseDate(value, out var day) ? day.ToString("d MMM yyyy", CultureInfo.InvariantCulture) : value;

  private static string Capital(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
