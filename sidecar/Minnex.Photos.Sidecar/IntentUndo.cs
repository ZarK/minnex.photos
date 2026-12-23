using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// <c>undo</c> and <c>putBack</c>: every revert restores the value from before the change, which
/// may be an earlier user value, and is itself a change set that can be reverted again (redo).
/// A key that a later change set again stays as it is and is counted as changed since; the rest
/// is still reverted, so an undo is never refused as a whole. No store is ever restored from a
/// snapshot.
/// </summary>
internal static class IntentUndo
{
  /// <summary>How many of a session's newest groups its Undo reaches back through.</summary>
  public const int SessionUndoDepth = 30;

  private const string ChangeSetColumns = "rowid, id, command, action, label, group_id, derivations";

  private sealed record ChangeSetRow(long RowId, string Id, string Command, string Action, string Label, string Group, IReadOnlyList<string> Derivations)
  {
    /// <summary>"Add as a copy": the user's join of minnex items, or the undo of separating them.</summary>
    public bool IsAddCopies => Command == "minnexItems.addCopies" || Action == AddCopiesAction;

    /// <summary>Undo of "Add as a copy": separating previously joined minnex items back to their own ids.</summary>
    public bool IsSeparate => Action == SeparateAction;

    /// <summary>"Not the same photo": the user's split, or the undo of a join.</summary>
    public bool IsSplit => Command == "splitFileCopy" || Action == SplitAction;

    /// <summary>"It is this photo": the user's join, or the undo of a split.</summary>
    public bool IsJoin => Action == JoinAction;
  }

  private const string AddCopiesAction = "copies.add";
  private const string SeparateAction = "copies.separate";
  private const string SplitAction = "copies.split";
  private const string JoinAction = "copies.join";

  private sealed class Tally
  {
    public int Reverted;
    public int ChangedSince;
    public int AlreadyReverted;
    public readonly HashSet<string> ChangedSinceItems = new(StringComparer.Ordinal);
    public readonly List<string> RevertedSets = new();

    public void Add(IntentChangeRow change, IntentRevertOutcome outcome)
    {
      switch (outcome)
      {
        case IntentRevertOutcome.Reverted:
          Reverted++;
          break;
        case IntentRevertOutcome.ChangedSince:
          ChangedSince++;
          if (change.MinnexItemId is not null)
          {
            ChangedSinceItems.Add(change.MinnexItemId);
          }

          break;
        default:
          AlreadyReverted++;
          break;
      }
    }
  }

  /// <summary>
  /// <c>undo</c> {changeSetId | group | session}: reverts whole change sets, the newest first. With
  /// {logId} or {field} it puts back single changes like <see cref="PutBack"/>.
  /// </summary>
  public static IntentRevertSummary Undo(IntentCommandContext c)
  {
    c.Payload.AllowOnly("changeSetId", "group", "session", "logId", "field", "surface");
    var forms = new[] { "changeSetId", "group", "session", "logId", "field" }.Where(c.Payload.Has).ToArray();
    if (forms.Length != 1)
    {
      throw new IntentValidationException("payload", "Give one of changeSetId, group, session, logId or field.");
    }

    switch (forms[0])
    {
      case "logId":
      case "field":
        return PutBack(c);
      case "changeSetId":
        {
          c.RequireTargetCount(0, string.Empty);
          var id = c.Payload.RequiredString("changeSetId");
          var set = ChangeSets(c.Write, $"SELECT {ChangeSetColumns} FROM intent_change_sets WHERE id = $id;", id).SingleOrDefault()
              ?? throw new IntentValidationException(c.Payload.Field("changeSetId"), $"No change set '{id}' exists.");
          return RevertSets(c, new[] { set });
        }

      case "group":
        {
          c.RequireTargetCount(0, string.Empty);
          var group = c.Payload.RequiredString("group");
          var sets = ChangeSets(c.Write, $"SELECT {ChangeSetColumns} FROM intent_change_sets WHERE group_id = $id ORDER BY rowid DESC;", group);
          return sets.Count > 0
              ? RevertSets(c, sets)
              : throw new IntentValidationException(c.Payload.Field("group"), $"No group '{group}' exists.");
        }

      default:
        {
          c.RequireTargetCount(0, string.Empty);
          var session = c.Payload.RequiredString("session");
          var sets = NewestUndoableGroup(c, session)
              ?? throw new IntentValidationException(c.Payload.Field("session"), "Nothing in this session can be undone.");
          return RevertSets(c, sets);
        }
    }
  }

  /// <summary>
  /// <c>putBack</c> {logId}: reverts one change. The history offers it on the newest change of each
  /// field only; an older change whose key was set again since is left and counted, never
  /// refused. {field, surface?} with minnex item targets: for each minnex item, reverts the newest
  /// change of that field (made on that surface) — the Put back of a source line or of a card.
  /// </summary>
  public static IntentRevertSummary PutBack(IntentCommandContext c)
  {
    c.Payload.AllowOnly("logId", "field", "surface", "changeSetId", "group", "session");
    var changes = new List<IntentChangeRow>();
    if (c.Payload.OptionalString("logId") is { } logId)
    {
      c.RequireTargetCount(0, string.Empty);
      var change = c.Write.Change(logId) ?? throw new IntentValidationException(c.Payload.Field("logId"), $"No change '{logId}' exists.");
      changes.Add(change);
    }
    else
    {
      var field = c.Payload.RequiredString("field");
      var surface = c.Payload.OptionalChoice("surface", IntentSurface.All.ToArray());
      foreach (var item in c.MinnexItemTargets())
      {
        if (NewestOnSurface(c.Write, IntentKey.Of(IntentTargetKind.MinnexItem, item.Id, field), surface) is { } change)
        {
          changes.Add(change);
        }
      }

      if (changes.Count == 0)
      {
        throw new IntentValidationException(c.Payload.Field("field"), surface is null ? "The targets have no change of this field." : "The targets have no change of this field made there.");
      }
    }

    var family = FamilyLinkChecks.Keys(c.Write);
    var tally = new Tally();
    c.Write.StartChangeSet(Draft(c, "revert", revertsChangeSetId: null));
    foreach (var change in changes)
    {
      tally.Add(change, c.Write.Revert(change));
    }

    var label = changes.Count == 1
        ? $"Reverted: {IntentHistory.Line(c.Write, c.Services, changes[0])}"
        : $"Reverted {IntentCommandContext.Count(changes.Count, "change", "changes")}";
    var derivations = changes.Select(change => change.ChangeSetId).Distinct(StringComparer.Ordinal)
        .SelectMany(id => ChangeSets(c.Write, $"SELECT {ChangeSetColumns} FROM intent_change_sets WHERE id = $id;", id))
        .SelectMany(set => set.Derivations)
        .Distinct(StringComparer.Ordinal)
        .ToArray();
    c.Write.FinishChangeSet(c.Request.Label ?? label, derivations);
    RequireFamilyFits(c, family);
    return Summary(tally);
  }

  /// <summary>An undo that would bring back family links that do not fit together keeps nothing.</summary>
  private static void RequireFamilyFits(IntentCommandContext c, IReadOnlySet<string> before) =>
      FamilyLinkChecks.RequireNoNewConflict(c, before, links => $"It would bring back relations that do not fit the family: {FamilyLinkChecks.List(links)}.");

  private static IntentRevertSummary RevertSets(IntentCommandContext c, IReadOnlyList<ChangeSetRow> sets)
  {
    var family = FamilyLinkChecks.Keys(c.Write);
    var tally = new Tally();
    foreach (var set in sets)
    {
      if (set.IsAddCopies)
      {
        RevertAddCopies(c, set, tally);
        continue;
      }

      if (set.IsSeparate)
      {
        RevertSeparate(c, set, tally);
        continue;
      }

      if (set.IsSplit)
      {
        RevertSplit(c, set, tally);
        continue;
      }

      if (set.IsJoin && RevertJoin(c, set, tally))
      {
        continue;
      }

      c.Write.StartChangeSet(Draft(c, "revert", set.Id));
      foreach (var change in c.Write.ChangesOf(set.Id).Reverse())
      {
        tally.Add(change, c.Write.Revert(change));
      }

      if (c.Write.FinishChangeSet(c.Request.Label ?? $"Undone: {set.Label}", set.Derivations) is not null)
      {
        tally.RevertedSets.Add(set.Id);
      }
    }

    RequireFamilyFits(c, family);
    return Summary(tally);
  }

  /// <summary>
  /// Undoes "Add as a copy": restores each retired minnex item with its original id, ordinal, timestamps, remaining
  /// file copies, aliases and events, clears the survivor's canonical choice if it moved back, and reverts the join's
  /// changes newest first so the same_photo decisions go, any replaced not_same_photo decisions return, and carried
  /// intent returns to the items it came from.
  /// </summary>
  private static void RevertAddCopies(IntentCommandContext c, ChangeSetRow set, Tally tally)
  {
    var changes = c.Write.ChangesOf(set.Id);
    if (AddCopiesOf(changes) is not (var survivorId, var from))
    {
      c.Write.StartChangeSet(Draft(c, "revert", set.Id));
      foreach (var change in changes.Reverse())
      {
        tally.Add(change, c.Write.Revert(change));
      }

      if (c.Write.FinishChangeSet(c.Request.Label ?? $"Undone: {set.Label}", set.Derivations) is not null)
      {
        tally.RevertedSets.Add(set.Id);
      }

      return;
    }

    var identity = c.Services.Identity
        ?? throw new IntentValidationException("command", "This library cannot move file copies between minnex items.");
    var resolvedSurvivor = c.Services.Targets.FindMinnexItem(c.Write, survivorId)?.Id ?? survivorId;

    c.Write.StartChangeSet(Draft(c, SeparateAction, set.Id));
    var restoredIds = new List<string>();
    var movedCopies = new HashSet<string>(StringComparer.Ordinal);
    foreach (var record in from.Where(item => item.Id != resolvedSurvivor))
    {
      var stillInSurvivor = record.FileCopyIds
          .Where(copyId => c.Services.Targets.FindFileCopy(c.Write, copyId)?.MinnexItemId == resolvedSurvivor)
          .ToList();
      var leftCount = record.FileCopyIds.Count - stillInSurvivor.Count;
      if (leftCount > 0)
      {
        tally.ChangedSince += leftCount;
        tally.ChangedSinceItems.Add(resolvedSurvivor);
      }

      if (stillInSurvivor.Count == 0)
      {
        continue;
      }

      identity.RestoreMinnexItem(c.Write, resolvedSurvivor, record);
      restoredIds.Add(record.Id);
      movedCopies.UnionWith(stillInSurvivor);
      foreach (var copyId in stillInSurvivor)
      {
        IntentCarry.MoveDrawnFaces(c.Write, copyId, record.Id);
      }

      RestoreIntentHistoryTarget(c.Write, resolvedSurvivor, record.Id, stillInSurvivor);
    }

    var canonical = IntentKey.Of(IntentTargetKind.MinnexItem, resolvedSurvivor, "canonical_copy");
    if (c.Write.ReadNode(canonical)?["fileCopyId"]?.GetValue<string>() is { } chosenCopy && movedCopies.Contains(chosenCopy))
    {
      c.Write.Set(canonical, null, minnexItemId: resolvedSurvivor, actor: IntentActor.Engine);
    }

    foreach (var change in changes.Reverse())
    {
      tally.Add(change, c.Write.Revert(change));
    }

    c.Write.Explain(0, new JsonObject
    {
      ["separate"] = new JsonObject
      {
        ["minnexItemId"] = resolvedSurvivor,
        ["restored"] = new JsonArray(restoredIds.Select(id => (JsonNode?)id).ToArray()),
      },
    });
    c.Write.Touch(resolvedSurvivor, null);
    foreach (var restoredId in restoredIds)
    {
      c.Write.Touch(restoredId, null);
    }

    c.Write.Queue(IntentWriteKind.FileCopies);
    var derivations = set.Derivations.Concat(c.Services.DerivationPlan.For(IntentWriteKind.FileCopies)).Distinct(StringComparer.Ordinal).ToArray();
    if (c.Write.FinishChangeSet(c.Request.Label ?? $"Undone: {set.Label}", derivations) is not null)
    {
      tally.RevertedSets.Add(set.Id);
    }
  }

  /// <summary>
  /// Undoes a separation (redo of "Add as a copy"): merges each still-active restored minnex item back with the
  /// survivor, reverts the separation's changes newest first so the same_photo decisions and carried intent return,
  /// carries any intent added since, and records an <c>addCopies</c> reason so this redo can itself be undone.
  /// </summary>
  private static void RevertSeparate(IntentCommandContext c, ChangeSetRow set, Tally tally)
  {
    var changes = c.Write.ChangesOf(set.Id);
    if (SeparateOf(changes) is not (var survivorId, var restored))
    {
      c.Write.StartChangeSet(Draft(c, "revert", set.Id));
      foreach (var change in changes.Reverse())
      {
        tally.Add(change, c.Write.Revert(change));
      }

      if (c.Write.FinishChangeSet(c.Request.Label ?? $"Undone: {set.Label}", set.Derivations) is not null)
      {
        tally.RevertedSets.Add(set.Id);
      }

      return;
    }

    var identity = c.Services.Identity
        ?? throw new IntentValidationException("command", "This library cannot move file copies between minnex items.");
    var current = c.Services.Targets.FindMinnexItem(c.Write, survivorId)?.Id;
    if (current is null)
    {
      return;
    }

    var activeRestored = restored
        .Where(id => id != current && c.Services.Targets.FindMinnexItem(c.Write, id)?.Id == id)
        .Distinct(StringComparer.Ordinal)
        .ToList();
    if (activeRestored.Count == 0)
    {
      tally.AlreadyReverted++;
      return;
    }

    c.Write.StartChangeSet(Draft(c, AddCopiesAction, set.Id));
    var snapshots = new Dictionary<string, RetiredMinnexItem>(StringComparer.Ordinal)
    {
      [current] = identity.SnapshotMinnexItem(c.Write, current),
    };
    foreach (var id in activeRestored)
    {
      snapshots[id] = identity.SnapshotMinnexItem(c.Write, id);
    }

    var retiredInOrder = new List<(string Survivor, string Retired)>();
    foreach (var id in activeRestored)
    {
      var survivor = identity.MergeMinnexItems(c.Write, current, id);
      if (survivor is null)
      {
        continue;
      }

      var retired = survivor == current ? id : current;
      retiredInOrder.Add((survivor, retired));
      current = survivor;
    }

    foreach (var change in changes.Reverse())
    {
      tally.Add(change, c.Write.Revert(change));
    }

    foreach (var (survivor, retired) in retiredInOrder)
    {
      foreach (var copy in c.Services.Targets.FileCopiesOf(c.Write, survivor))
      {
        IntentCarry.MoveDrawnFaces(c.Write, copy.Id, survivor);
      }

      IntentCarry.Merge(c.Write, c.Services.Targets, survivor, retired);
    }

    c.Write.Explain(0, IntentItemCommands.BuildAddCopiesReason(current, snapshots));
    c.Write.Touch(current, null);
    c.Write.AddCreated("minnexItemId", current);
    c.Write.Queue(IntentWriteKind.FileCopies);
    var derivations = set.Derivations.Concat(c.Services.DerivationPlan.For(IntentWriteKind.FileCopies)).Distinct(StringComparer.Ordinal).ToArray();
    if (c.Write.FinishChangeSet(c.Request.Label ?? $"Undone: {set.Label}", derivations) is not null)
    {
      tally.RevertedSets.Add(set.Id);
    }
  }

  /// <summary>Moves a restored minnex item's own historical intent rows back from the survivor's history.</summary>
  private static void RestoreIntentHistoryTarget(IntentWriteContext write, string survivorId, string restoredId, IReadOnlyList<string> restoredCopyIds)
  {
    var repointItem = write.Command("""
        UPDATE intent_changes
        SET minnex_item_id = $restored
        WHERE minnex_item_id = $survivor AND target_kind = 'minnex_item' AND target_id = $restored;
        """);
    repointItem.Parameters.AddWithValue("$restored", restoredId);
    repointItem.Parameters.AddWithValue("$survivor", survivorId);
    repointItem.ExecuteNonQuery();

    foreach (var copyId in restoredCopyIds)
    {
      var repointCopy = write.Command("""
          UPDATE intent_changes
          SET minnex_item_id = $restored
          WHERE minnex_item_id = $survivor AND target_kind = 'file_copy' AND target_id = $copyId;
          """);
      repointCopy.Parameters.AddWithValue("$restored", restoredId);
      repointCopy.Parameters.AddWithValue("$survivor", survivorId);
      repointCopy.Parameters.AddWithValue("$copyId", copyId);
      repointCopy.ExecuteNonQuery();
    }
  }

  private static (string SurvivorId, IReadOnlyList<RetiredMinnexItem> From)? AddCopiesOf(IReadOnlyList<IntentChangeRow> changes)
  {
    var reason = changes.Select(change => IntentJson.Parse(change.Reason)?["addCopies"]).FirstOrDefault(node => node is not null);
    if (reason?["minnexItemId"]?.GetValue<string>() is not { } survivorId || reason["from"] is not JsonObject fromObj)
    {
      return null;
    }

    var records = new List<RetiredMinnexItem>(fromObj.Count);
    foreach (var entry in fromObj)
    {
      if (entry.Value is JsonObject snapshot)
      {
        records.Add(IntentItemCommands.DeserializeSnapshot(snapshot));
      }
    }

    return (survivorId, records);
  }

  private static (string SurvivorId, IReadOnlyList<string> Restored)? SeparateOf(IReadOnlyList<IntentChangeRow> changes)
  {
    var reason = changes.Select(change => IntentJson.Parse(change.Reason)?["separate"]).FirstOrDefault(node => node is not null);
    if (reason?["minnexItemId"]?.GetValue<string>() is not { } survivorId || reason["restored"] is not JsonArray restoredArray)
    {
      return null;
    }

    return (survivorId, restoredArray.Select(node => node!.GetValue<string>()).ToArray());
  }

  /// <summary>
  /// The undo of "Not the same photo" is "It is this photo": the file copy joins the minnex item
  /// again, and a minnex item it leaves empty merges into it. The split's log is not reverted,
  /// because the split-off minnex item may have received intent of its own since.
  /// </summary>
  private static void RevertSplit(IntentCommandContext c, ChangeSetRow set, Tally tally)
  {
    if (SplitOf(c, set) is not (var minnexItemId, var fileCopyId) || c.Services.Targets.FindFileCopy(c.Write, fileCopyId) is not { } copy)
    {
      return;
    }

    if (copy.MinnexItemId == minnexItemId)
    {
      tally.AlreadyReverted++;
      return;
    }

    var identity = c.Services.Identity
        ?? throw new IntentValidationException("command", "This library cannot move file copies between minnex items.");
    c.Write.StartChangeSet(Draft(c, "copies.join", set.Id));
    IntentItemCommands.JoinCopy(c.Write, c.Services, identity, minnexItemId, copy);
    tally.Reverted++;
    if (c.Write.FinishChangeSet(c.Request.Label ?? $"Reverted: {copy.FileName} is not this photo", c.Services.DerivationPlan.For(IntentWriteKind.FileCopies)) is not null)
    {
      tally.RevertedSets.Add(set.Id);
    }
  }

  /// <summary>
  /// The undo of "It is this photo" is "Not the same photo" without a decision of its own: the file copy moves out to
  /// a minnex item of its own again with its faces, and receives a copy of the photo's intent as a split gives it; then
  /// the join's changes are reverted, which puts back the decisions the join removed, the intent it carried and the
  /// answers of the file's faces, which its own photo finds again. A join whose file copy has left the minnex item
  /// since, or is its only one, is reverted change by change. Returns whether the file copy moved out.
  /// </summary>
  private static bool RevertJoin(IntentCommandContext c, ChangeSetRow set, Tally tally)
  {
    var changes = c.Write.ChangesOf(set.Id);
    var join = changes.Select(change => IntentJson.Parse(change.Reason)?["join"]).FirstOrDefault(reason => reason is not null);
    if (join?["fileCopyId"]?.GetValue<string>() is not { } fileCopyId
        || join["minnexItemId"]?.GetValue<string>() is not { } minnexItemId
        || c.Services.Identity is not { } identity
        || c.Services.Targets.FindFileCopy(c.Write, fileCopyId)?.MinnexItemId != minnexItemId
        || c.Services.Targets.FileCopiesOf(c.Write, minnexItemId).Count < 2)
    {
      return false;
    }

    c.Write.StartChangeSet(Draft(c, SplitAction, set.Id));
    var newItemId = identity.SplitFileCopy(c.Write, minnexItemId, fileCopyId);
    IntentCarry.CopyToSplit(c.Write, minnexItemId, newItemId);
    var canonical = IntentKey.Of(IntentTargetKind.MinnexItem, minnexItemId, "canonical_copy");
    if (c.Write.ReadNode(canonical)?["fileCopyId"]?.GetValue<string>() == fileCopyId)
    {
      c.Write.Set(canonical, null, minnexItemId: minnexItemId, actor: IntentActor.Engine);
    }

    foreach (var change in changes.Reverse())
    {
      tally.Add(change, c.Write.Revert(change));
    }

    // A face drawn on the file goes with it, wherever the reverted join left it.
    IntentCarry.MoveDrawnFaces(c.Write, fileCopyId, newItemId);

    // The undo of this undo joins the file copy again.
    c.Write.Explain(0, new JsonObject { ["split"] = new JsonObject { ["fileCopyId"] = fileCopyId, ["minnexItemId"] = minnexItemId, ["newMinnexItemId"] = newItemId } });
    c.Write.Touch(newItemId, null);
    c.Write.AddCreated("minnexItemId", newItemId);
    var derivations = set.Derivations.Concat(c.Services.DerivationPlan.For(IntentWriteKind.FileCopies)).Distinct(StringComparer.Ordinal).ToArray();
    if (c.Write.FinishChangeSet(c.Request.Label ?? $"Undone: {set.Label}", derivations) is not null)
    {
      tally.RevertedSets.Add(set.Id);
    }

    return true;
  }

  /// <summary>
  /// The minnex item a split took a file copy from, and the file copy, from the reason its changes record; the item is
  /// the one the reason names, else the one the change was made for.
  /// </summary>
  private static (string MinnexItemId, string FileCopyId)? SplitOf(IntentCommandContext c, ChangeSetRow set)
  {
    var split = c.Write.ChangesOf(set.Id)
        .Select(change => (Change: change, Reason: IntentJson.Parse(change.Reason)?["split"]))
        .FirstOrDefault(entry => entry.Reason is not null);
    var minnexItemId = split.Reason?["minnexItemId"]?.GetValue<string>() ?? split.Change?.MinnexItemId;
    return split.Reason?["fileCopyId"]?.GetValue<string>() is { } fileCopyId && minnexItemId is not null ? (minnexItemId, fileCopyId) : null;
  }

  /// <summary>
  /// The newest group of a session, among its last 30, that still has something to undo: a
  /// change whose key still holds its result, or a split whose file copy has not joined again.
  /// </summary>
  private static IReadOnlyList<ChangeSetRow>? NewestUndoableGroup(IntentCommandContext c, string session)
  {
    var command = c.Write.Command("""
        SELECT group_id FROM intent_change_sets
        WHERE session_id = $session AND command NOT IN ('undo', 'putBack')
        GROUP BY group_id ORDER BY MAX(rowid) DESC LIMIT $depth;
        """);
    command.Parameters.AddWithValue("$session", session);
    command.Parameters.AddWithValue("$depth", SessionUndoDepth);
    var groups = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        groups.Add(reader.GetString(0));
      }
    }

    foreach (var group in groups)
    {
      var sets = ChangeSets(c.Write, $"SELECT {ChangeSetColumns} FROM intent_change_sets WHERE group_id = $id ORDER BY rowid DESC;", group);
      if (sets.Any(set => CanUndo(c, set)))
      {
        return sets;
      }
    }

    return null;
  }

  private static bool CanUndo(IntentCommandContext c, ChangeSetRow set)
  {
    // An undo that is itself not undone already took the whole set back.
    if (UndoneBySet(c.Write, set.Id))
    {
      return false;
    }

    if (set.IsAddCopies)
    {
      return AddCopiesOf(c.Write.ChangesOf(set.Id)) is (var survivorId, var from)
          && c.Services.Targets.FindMinnexItem(c.Write, survivorId)?.Id is { } resolvedSurvivor
          && from.Any(item => item.Id != resolvedSurvivor && item.FileCopyIds.Any(copyId => c.Services.Targets.FindFileCopy(c.Write, copyId)?.MinnexItemId == resolvedSurvivor));
    }

    if (set.IsSeparate)
    {
      return SeparateOf(c.Write.ChangesOf(set.Id)) is (var survivorId, var restored)
          && c.Services.Targets.FindMinnexItem(c.Write, survivorId) is not null
          && restored.Any(id => c.Services.Targets.FindMinnexItem(c.Write, id)?.Id == id);
    }

    if (set.IsSplit)
    {
      return SplitOf(c, set) is (var minnexItemId, var fileCopyId) && c.Services.Targets.FindFileCopy(c.Write, fileCopyId)?.MinnexItemId != minnexItemId;
    }

    return c.Write.ChangesOf(set.Id).Any(change => c.Write.Setter(change.Key) == c.Write.ResultOf(change));
  }

  private static bool UndoneBySet(IntentSqlContext ctx, string changeSetId)
  {
    var command = ctx.Command("SELECT id FROM intent_change_sets WHERE reverts_change_set_id = $id ORDER BY rowid DESC;");
    command.Parameters.AddWithValue("$id", changeSetId);
    var reverts = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        reverts.Add(reader.GetString(0));
      }
    }

    return reverts.Any(revert => !UndoneBySet(ctx, revert));
  }

  /// <summary>The newest change of a key, made on the surface when one is given.</summary>
  private static IntentChangeRow? NewestOnSurface(IntentWriteContext write, IntentKey key, string? surface)
  {
    if (surface is null)
    {
      return write.Newest(key);
    }

    var command = write.Command($"""
        SELECT {IntentWriteContext.ChangeColumnsOf("c")}
        FROM intent_changes AS c JOIN intent_change_sets AS s ON s.id = c.change_set_id
        WHERE c.target_kind = $kind AND c.target_id = $id AND c.field = $field AND c.target_id2 IS $id2 AND s.surface = $surface
        ORDER BY c.rowid DESC LIMIT 1;
        """);
    command.Parameters.AddWithValue("$kind", key.TargetKind);
    command.Parameters.AddWithValue("$id", key.TargetId);
    command.Parameters.AddWithValue("$field", key.Field);
    command.Parameters.AddWithValue("$id2", (object?)key.TargetId2 ?? DBNull.Value);
    command.Parameters.AddWithValue("$surface", surface);
    using var reader = command.ExecuteReader();
    return reader.Read() ? IntentWriteContext.ReadChange(reader) : null;
  }

  private static List<ChangeSetRow> ChangeSets(IntentSqlContext ctx, string sql, string id)
  {
    var command = ctx.Command(sql);
    command.Parameters.AddWithValue("$id", id);
    var sets = new List<ChangeSetRow>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var derivations = JsonNode.Parse(reader.GetString(6))!.AsArray().Select(item => item!.GetValue<string>()).ToArray();
      sets.Add(new ChangeSetRow(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), derivations));
    }

    return sets;
  }

  private static IntentChangeSetDraft Draft(IntentCommandContext c, string action, string? revertsChangeSetId) => new(
      c.Request.Command,
      action,
      c.Surface,
      c.Request.Group ?? c.UndoGroup,
      c.Request.Session,
      c.Request.TraceId,
      c.Request.SpanId,
      revertsChangeSetId);

  private static IntentRevertSummary Summary(Tally tally) =>
      new(tally.RevertedSets, tally.Reverted, tally.ChangedSince, tally.ChangedSinceItems.Count, tally.AlreadyReverted);
}
