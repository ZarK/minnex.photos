using System.Globalization;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

/// <summary>A command handler: it validates the command and writes its changes through <see cref="IntentCommandContext.Write"/>.</summary>
internal delegate void IntentCommandHandler(IntentCommandContext command);

/// <summary>
/// What a command handler works with: the write transaction, the request, its payload and the
/// services. Target lookups validate as they resolve: an unknown or removed target is a
/// VALIDATION_ERROR naming <c>targets[i]</c>.
/// </summary>
internal sealed class IntentCommandContext
{
  /// <summary>How many merges a person reference follows before it counts as broken.</summary>
  private const int MaxMergeSteps = 20;

  private string? undoGroup;

  public IntentCommandContext(IntentWriteContext write, IntentCommandRequest request, IntentServices services, string action)
  {
    Write = write;
    Request = request;
    Services = services;
    Action = action;
    Payload = new IntentPayload(request.Payload);
  }

  public IntentWriteContext Write { get; }

  public IntentCommandRequest Request { get; }

  public IntentServices Services { get; }

  public IntentPayload Payload { get; }

  /// <summary>The action of the user-intent catalogue this command records, for example <c>time.set</c>.</summary>
  public string Action { get; set; }

  /// <summary>The sentence for the undo notice and the history, when the request gives none.</summary>
  public string? Label { get; set; }

  public string Surface => Request.Surface;

  /// <summary>The group of the change sets an undo writes, when the request names none: one per undo.</summary>
  public string UndoGroup => undoGroup ??= Write.NewId("intent_group");

  public IReadOnlyList<string> Targets => Request.Targets;

  public void RequireTargetCount(int count, string what)
  {
    if (Targets.Count != count)
    {
      throw new IntentValidationException("targets", count == 0
          ? "This command takes no targets."
          : $"This command takes {count.ToString(CultureInfo.InvariantCulture)} target{(count == 1 ? string.Empty : "s")}: {what}.");
    }
  }

  public void RequireTargets(string what)
  {
    if (Targets.Count == 0)
    {
      throw new IntentValidationException("targets", $"This command needs {what}.");
    }
  }

  /// <summary>The minnex items the targets name, aliases resolved, each once, in the order given.</summary>
  public IReadOnlyList<IntentMinnexItem> MinnexItemTargets()
  {
    RequireTargets("one or more minnex items");
    var items = new List<IntentMinnexItem>(Targets.Count);
    var seen = new HashSet<string>(StringComparer.Ordinal);
    for (var index = 0; index < Targets.Count; index++)
    {
      var item = MinnexItem(Targets[index], TargetField(index));
      if (seen.Add(item.Id))
      {
        items.Add(item);
      }
    }

    return items;
  }

  public IntentMinnexItem SingleMinnexItemTarget()
  {
    RequireTargetCount(1, "a minnex item");
    return MinnexItem(Targets[0], TargetField(0));
  }

  public IntentMinnexItem MinnexItem(string id, string field) =>
      Services.Targets.FindMinnexItem(Write, id)
      ?? throw new IntentValidationException(field, $"No minnex item '{id}' exists.");

  public IntentFileCopy FileCopy(string id, string field) =>
      Services.Targets.FindFileCopy(Write, id)
      ?? throw new IntentValidationException(field, $"No file copy '{id}' exists.");

  /// <summary>
  /// A person id resolved through merges to the person it stands for now. The person must exist;
  /// a removed person is accepted only when <paramref name="allowRemoved"/> is set.
  /// </summary>
  public string Person(string id, string field, bool allowRemoved = false)
  {
    var current = id;
    for (var step = 0; step <= MaxMergeSteps; step++)
    {
      var command = Write.Command("SELECT state, merged_into_person_id FROM persons WHERE id = $id;");
      command.Parameters.AddWithValue("$id", current);
      using var reader = command.ExecuteReader();
      if (!reader.Read() || reader.IsDBNull(0))
      {
        throw new IntentValidationException(field, $"No person '{id}' exists.");
      }

      if (!reader.IsDBNull(1))
      {
        current = reader.GetString(1);
        continue;
      }

      if (reader.GetString(0) == "removed" && !allowRemoved)
      {
        throw new IntentValidationException(field, $"The person '{id}' is removed.");
      }

      return current;
    }

    throw new IntentValidationException(field, $"The person '{id}' is merged in a chain longer than {MaxMergeSteps.ToString(CultureInfo.InvariantCulture)} steps.");
  }

  /// <summary>
  /// A person who is not a pet: a pet is named only on an animal's face, never on a person's, and it has no home or workplace of
  /// its own, so the places that tell whose place a photo was taken at and where a person lived are people's only.
  /// </summary>
  public string HumanPerson(string id, string field, string because = "A pet has no face to name.")
  {
    var person = Person(id, field);
    return IntentPetCommands.IsPet(Write, person) ? throw new IntentValidationException(field, because) : person;
  }

  public string PersonTarget(int index = 0) => Person(Targets[index], TargetField(index));

  /// <summary>An entity (album, folder, home, workplace, user place) that exists and is not removed or deleted.</summary>
  public string Entity(string targetKind, string id, string field)
  {
    var table = IntentStoreRegistry.Entities[targetKind].Table;
    var command = Write.Command($"SELECT state FROM {table} WHERE id = $id;");
    command.Parameters.AddWithValue("$id", id);
    return command.ExecuteScalar() is "active"
        ? id
        : throw new IntentValidationException(field, $"No {targetKind.Replace('_', ' ')} '{id}' exists.");
  }

  /// <summary>The current value of one field of an entity, or null.</summary>
  public JsonNode? EntityField(string targetKind, string id, string field) => Write.ReadNode(IntentKey.Of(targetKind, id, field));

  public static string TargetField(int index) => $"targets[{index.ToString(CultureInfo.InvariantCulture)}]";

  /// <summary>Sets minnex item keys in one change per item; returns how many items changed.</summary>
  public int SetForItems(IReadOnlyList<IntentMinnexItem> items, string field, Func<IntentMinnexItem, JsonNode?> value, JsonNode? reason = null)
  {
    var changed = 0;
    foreach (var item in items)
    {
      if (Write.Set(IntentKey.Of(IntentTargetKind.MinnexItem, item.Id, field), value(item), minnexItemId: item.Id, reason: reason) is not null)
      {
        changed++;
      }
    }

    return changed;
  }

  /// <summary>Sets one value on a minnex item key of every item; the value is converted once.</summary>
  public int SetForItems(IReadOnlyList<IntentMinnexItem> items, string field, JsonNode? value, JsonNode? reason = null)
  {
    if (items.Count == 0)
    {
      return 0;
    }

    var text = IntentWriteContext.Canonical(IntentKey.Of(IntentTargetKind.MinnexItem, items[0].Id, field), value);
    var reasonText = reason is null ? null : IntentJson.Text(reason);
    var changed = 0;
    foreach (var item in items)
    {
      if (Write.SetCanonical(IntentKey.Of(IntentTargetKind.MinnexItem, item.Id, field), text, minnexItemId: item.Id, reasonText: reasonText) is not null)
      {
        changed++;
      }
    }

    return changed;
  }

  public static string Count(int count, string singular, string plural) =>
      $"{count.ToString("N0", CultureInfo.InvariantCulture)} {(count == 1 ? singular : plural)}";
}
