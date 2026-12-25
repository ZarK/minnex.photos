using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The only writer of user intent. A command runs in one write transaction that takes an
/// interactive write turn, so it goes before every pipeline write that waits: validate, write the
/// intent rows and one log entry per changed key, set <c>has_user_intent</c>, commit, and return
/// the log ids, the affected minnex items and persons and the derivations it queued.
/// </summary>
internal sealed class IntentService
{
  public const int MaxTargets = 100_000;
  private const int MaxIdLength = 200;

  private readonly string databasePath;
  private readonly IntentServices services;
  private readonly Func<DateTimeOffset> utcNow;
  private readonly Func<string, string> newId;

  public IntentService(string databasePath, IntentServices services, Func<DateTimeOffset>? utcNow = null, Func<string, string>? newId = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.services = services;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    // Time-ordered ids: new log rows land next to each other in the id index.
    this.newId = newId ?? (prefix => $"{prefix}_{Guid.CreateVersion7():N}");
  }

  public IntentServices Services => services;

  /// <summary>Raised after a command committed a change set, so derivations start without polling.</summary>
  public event Action? ChangeSetCommitted;

  /// <summary>Raised after toggling <c>favorites.importFromSources</c> materialized or removed imported favorites.</summary>
  public event Action<IReadOnlyList<string>>? FavoritesChanged;

  public IntentCommandResult Execute(IntentCommandRequest request)
  {
    var (result, notifyCommit, changedFavorites) = Apply(request);
    if (!request.DryRun)
    {
      if (result.ChangeSetId is not null || notifyCommit)
      {
        ChangeSetCommitted?.Invoke();
      }

      if (result.Derivations.Contains("pet_matches") || result.Derivations.Contains("leaves:pet"))
      {
        PetDetectionRules.Changed(databasePath);
      }

      if (changedFavorites.Count > 0)
      {
        FavoritesChanged?.Invoke(changedFavorites);
      }

      // Outside the write turn, and in the background: the answer never waits for the disk work.
      PipelineSqlite.CheckpointInBackgroundIfDue(databasePath);
    }

    return result;
  }

  private (IntentCommandResult Result, bool NotifyCommit, IReadOnlyList<string> ChangedFavorites) Apply(IntentCommandRequest request)
  {
    var entry = IntentCommandCatalog.Find(request.Command)
        ?? throw new IntentValidationException("command", $"'{request.Command}' is not an intent command.");
    CheckEnvelope(request);
    // Work a command does before its write turn, such as rendering a file, never holds the turn; a command that fails takes it back.
    var prepared = entry.Prepare?.Invoke(request, services);
    try
    {
      var outcome = Run(entry, prepared?.Request ?? request);
      if (request.DryRun)
      {
        prepared?.Discard?.Invoke();
      }

      return outcome;
    }
    catch
    {
      prepared?.Discard?.Invoke();
      throw;
    }
  }

  private (IntentCommandResult Result, bool NotifyCommit, IReadOnlyList<string> ChangedFavorites) Run(IntentCommandCatalog.Entry entry, IntentCommandRequest request)
  {
    using var connection = PipelineSqlite.OpenInteractiveWriter(databasePath);
    using var turn = PipelineSqlite.TakeWriteTurn(databasePath, WriteTurnPriority.Interactive);
    using var transaction = connection.BeginTransaction(deferred: false);
    var trackFavoritesSetting = !request.DryRun
        && (entry.Revert is not null || string.Equals(request.Command, "settings.set", StringComparison.Ordinal));
    var favoritesBefore = false;
    if (trackFavoritesSetting)
    {
      using var favCheck = connection.CreateCommand();
      favCheck.Transaction = transaction;
      favoritesBefore = ImportedFavorites.IsEnabled(favCheck);
    }

    using var write = new IntentWriteContext(connection, transaction, utcNow(), request.Origin, newId);
    var command = new IntentCommandContext(write, request, services, entry.Action);
    IntentRevertSummary? revert = null;
    string resolvedLabel;
    if (entry.Revert is not null)
    {
      revert = entry.Revert(command);
      resolvedLabel = request.Label ?? command.Label ?? request.Command;
    }
    else
    {
      write.StartChangeSet(new IntentChangeSetDraft(request.Command, entry.Action, request.Surface, request.Group, request.Session, request.TraceId, request.SpanId));
      entry.Handler!(command);
      var derivations = IntentDerivationPlan.Union(services.DerivationPlan, write.WriteKinds);
      resolvedLabel = request.Label ?? command.Label ?? request.Command;
      write.FinishChangeSet(resolvedLabel, derivations, command.Action);
    }

    if (write.MinnexItems.Count > 0 && request.Origin != IntentActor.Engine)
    {
      services.Targets.MarkHasUserIntent(write, write.MinnexItems);
    }

    if (!request.DryRun && write.ScanItems.Count > 0)
    {
      using var scanCommand = connection.CreateCommand();
      scanCommand.Transaction = transaction;
      CaptureProfileStore.SyncEffectiveScan(scanCommand, write.ScanItems);
    }

    var changeSetId = write.ChangeSetIds.Count > 0 ? write.ChangeSetIds[^1] : null;
    var group = changeSetId is null ? request.Group : write.GroupOf(changeSetId);
    var materializedAlbums = 0;
    if (!request.DryRun && ImportedAlbums.IsEnablingSettingWrite(request))
    {
      using var albumCommand = connection.CreateCommand();
      albumCommand.Transaction = transaction;
      materializedAlbums = ImportedAlbums.ApplyLibrary(albumCommand, utcNow(), group);
    }

    IReadOnlyList<string> changedFavorites = Array.Empty<string>();
    if (trackFavoritesSetting)
    {
      using var favCommand = connection.CreateCommand();
      favCommand.Transaction = transaction;
      var favoritesAfter = ImportedFavorites.IsEnabled(favCommand);
      if (favoritesAfter != favoritesBefore)
      {
        changedFavorites = ImportedFavorites.ApplySettingChange(favCommand, favoritesAfter);
      }
    }

    if (request.DryRun)
    {
      transaction.Rollback();
      var dryResult = new IntentCommandResult(
          request.Command,
          null,
          null,
          Array.Empty<string>(),
          write.MinnexItems.ToArray(),
          write.Persons.ToArray(),
          write.QueuedDerivations.ToArray(),
          new Dictionary<string, JsonNode?>(write.Created, StringComparer.Ordinal),
          revert,
          resolvedLabel,
          DryRun: true);
      return (dryResult, false, Array.Empty<string>());
    }

    transaction.Commit();
    PipelineSqlite.NoteCommit(connection, databasePath);
    var result = new IntentCommandResult(
        request.Command,
        changeSetId,
        group,
        write.LogIds.ToArray(),
        write.MinnexItems.ToArray(),
        write.Persons.ToArray(),
        write.QueuedDerivations.ToArray(),
        new Dictionary<string, JsonNode?>(write.Created, StringComparer.Ordinal),
        revert,
        resolvedLabel,
        DryRun: false);
    return (result, materializedAlbums > 0, changedFavorites);
  }

  /// <summary>
  /// Carries the intent of a minnex item that was merged into another (duplicate detection or the
  /// user's "It is this photo"), inside the caller's write transaction, which holds the write
  /// turn. The carried values are one change set with origin engine. Returns the surviving item's
  /// values that a carried value displaced, for the identity service's displaced_value events.
  /// </summary>
  public IReadOnlyList<(IntentKey Key, string Value)> CarryMerge(Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction transaction, string survivorId, string retiredId)
  {
    using var write = new IntentWriteContext(connection, transaction, utcNow(), IntentActor.Engine, newId);
    write.StartChangeSet(new IntentChangeSetDraft("minnexItems.merge", "engine.carry", IntentSurface.Engine, null, null, null, null));
    var displaced = IntentCarry.Merge(write, services.Targets, survivorId, retiredId);
    var carried = write.ChangeCount > 0;
    write.FinishChangeSet("Intent carried from a merged photo", IntentDerivationPlan.Union(services.DerivationPlan, new[] { IntentWriteKind.FileCopies }));
    // A merge that carried nothing gives the surviving item no user intent it did not have.
    if (carried && write.MinnexItems.Count > 0)
    {
      services.Targets.MarkHasUserIntent(write, write.MinnexItems);
    }

    return displaced;
  }

  /// <summary>
  /// Copies the intent of a minnex item to the minnex item a split made of one of its file copies,
  /// inside the caller's write transaction, as one change set with origin engine. A choice to
  /// show the moved file copy no longer names a file copy of the original minnex item, so it is
  /// cleared there. The intent service's own "Not the same photo" does this itself.
  /// </summary>
  public void CarrySplit(Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction transaction, string originalId, string newMinnexItemId, string movedFileCopyId)
  {
    using var write = new IntentWriteContext(connection, transaction, utcNow(), IntentActor.Engine, newId);
    write.StartChangeSet(new IntentChangeSetDraft("minnexItems.split", "engine.carry", IntentSurface.Engine, null, null, null, null));
    IntentCarry.CopyToSplit(write, originalId, newMinnexItemId);
    IntentCarry.MoveDrawnFaces(write, movedFileCopyId, newMinnexItemId);
    IntentCarry.CopyFacesToSplit(write, originalId, newMinnexItemId);
    var canonical = IntentKey.Of(IntentTargetKind.MinnexItem, originalId, "canonical_copy");
    if (write.ReadNode(canonical)?["fileCopyId"]?.GetValue<string>() == movedFileCopyId)
    {
      write.Set(canonical, null, minnexItemId: originalId, actor: IntentActor.Engine);
    }

    var carried = write.ChangeCount > 0;
    write.FinishChangeSet("Intent copied to a photo split off", IntentDerivationPlan.Union(services.DerivationPlan, new[] { IntentWriteKind.FileCopies }));
    if (carried && write.MinnexItems.Count > 0)
    {
      services.Targets.MarkHasUserIntent(write, write.MinnexItems);
    }
  }

  /// <summary>
  /// Folds the faces found on other files of these minnex items into the faces of the files they show
  /// (<see cref="IntentCarry.FoldCopyFaces"/>), inside the caller's write transaction, which holds the write turn.
  /// The answers it moves are one change set with origin engine. Returns how many faces stopped being current.
  /// </summary>
  public int FoldCopyFaces(Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction transaction, IEnumerable<string> minnexItemIds)
  {
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    using var write = new IntentWriteContext(connection, transaction, utcNow(), IntentActor.Engine, newId);
    write.StartChangeSet(new IntentChangeSetDraft("faces.fold", "engine.carry", IntentSurface.Engine, null, null, null, null));
    var folded = minnexItemIds.Sum(minnexItemId => IntentCarry.FoldCopyFaces(write, minnexItemId));
    // The owners of the folded faces are learnt again by the caller's request, for every item, moved answers or not.
    write.FinishChangeSet("Faces found again in another file of this photo", Array.Empty<string>());
    return folded;
  }

  /// <summary>
  /// Folds nested auto-detected animal faces of these minnex items into their surviving enclosing animal boxes
  /// (<see cref="IntentCarry.FoldNestedAnimalFaces"/>), inside the caller's write transaction, which holds the write
  /// turn. Any moved user intent is recorded as one engine change set. Returns how many nested animal faces folded,
  /// and appends every item that actually changed to <paramref name="foldedItems"/> when supplied.
  /// </summary>
  public int FoldNestedAnimalFaces(
      Microsoft.Data.Sqlite.SqliteConnection connection,
      Microsoft.Data.Sqlite.SqliteTransaction transaction,
      IEnumerable<string> minnexItemIds,
      ICollection<string>? foldedItems = null)
  {
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    using var write = new IntentWriteContext(connection, transaction, utcNow(), IntentActor.Engine, newId);
    write.StartChangeSet(new IntentChangeSetDraft("faces.fold", "engine.carry", IntentSurface.Engine, null, null, null, null));
    var folded = 0;
    foreach (var minnexItemId in minnexItemIds)
    {
      var count = IntentCarry.FoldNestedAnimalFaces(write, minnexItemId);
      if (count > 0)
      {
        folded += count;
        foldedItems?.Add(minnexItemId);
      }
    }

    write.FinishChangeSet("Nested pet detections collapsed into one animal box", Array.Empty<string>());
    return folded;
  }

  public IntentHistoryPage MinnexItemHistory(string minnexItemId, int offset, int limit) =>
      Read(ctx => IntentHistory.MinnexItem(ctx, services, minnexItemId, offset, limit));

  /// <summary>The user intent of a minnex item now, with the change that set each value (the source lines' "Set by you · Put back").</summary>
  public JsonObject MinnexItemIntent(string minnexItemId) =>
      Read(ctx => IntentHistory.MinnexItemIntent(ctx, services, minnexItemId));

  public IntentHistoryPage PersonHistory(string personId, int offset, int limit) =>
      Read(ctx => IntentHistory.Person(ctx, services, personId, offset, limit));

  public IntentHistoryPage SettingsHistory(int offset, int limit) =>
      Read(ctx => IntentHistory.Settings(ctx, services, offset, limit));

  /// <summary><c>settings.get</c>: every library setting and this host's viewer preferences, with defaults.</summary>
  public JsonObject Settings() => Read(ctx => IntentSettings.Get(ctx, services.HostId));

  /// <summary>
  /// The change sets written after a cursor, oldest first: what <c>intent.applied</c> announces
  /// (the change set, its log entries' targets and the derivations it queued). The cursor of the
  /// last one is where the next read starts.
  /// </summary>
  public JsonObject ChangesAfter(long cursor, int limit, int? idsCap = null) => Read(ctx => Changes(ctx, "rowid > $cursor ORDER BY rowid", cursor, limit, idsCap));

  /// <summary>
  /// The change sets written before a cursor, newest first, for a history of what was done: the cursor of the
  /// last one is where the next, older read starts. <paramref name="cursor"/> 0 starts at the newest.
  /// </summary>
  public JsonObject ChangesBefore(long cursor, int limit, int? idsCap = null) =>
      Read(ctx => Changes(ctx, "($cursor = 0 OR rowid < $cursor) ORDER BY rowid DESC", cursor, limit, idsCap));

  /// <summary>
  /// The change sets with these ids, in feed order, each with its cursor and time, so a reader can find it in a history
  /// of what was done: a background work names the changes it follows by id. Ids of no change set are left out.
  /// </summary>
  public JsonObject ChangesById(IReadOnlyList<string> changeSetIds, int? idsCap = null) =>
      Read(ctx => Changes(ctx, "id IN (SELECT value FROM json_each($ids)) ORDER BY rowid", 0, changeSetIds.Count, idsCap, changeSetIds));

  /// <param name="idsCap">
  /// The most photo and person ids listed for one change set (a bulk change can name a hundred thousand); how many
  /// there are is told as <c>minnexItemCount</c> and <c>personCount</c>. Null lists them all.
  /// </param>
  private static JsonObject Changes(IntentSqlContext ctx, string whereAndOrder, long cursor, int limit, int? idsCap, IReadOnlyList<string>? changeSetIds = null)
  {
    var command = ctx.Command($"""
        SELECT rowid, id, command, action, label, surface, origin, group_id, session_id, reverts_change_set_id, derivations, created_at, change_count
        FROM intent_change_sets WHERE {whereAndOrder} LIMIT $limit;
        """);
    command.Parameters.AddWithValue("$cursor", cursor);
    command.Parameters.AddWithValue("$limit", limit);
    if (changeSetIds is not null)
    {
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(changeSetIds));
    }
    var sets = new JsonArray();
    var next = cursor;
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        next = reader.GetInt64(0);
        sets.Add(new JsonObject
        {
          ["cursor"] = next,
          ["changeSetId"] = reader.GetString(1),
          ["command"] = reader.GetString(2),
          ["action"] = reader.GetString(3),
          ["label"] = reader.GetString(4),
          ["surface"] = reader.GetString(5),
          ["origin"] = reader.GetString(6),
          ["group"] = reader.GetString(7),
          ["session"] = reader.IsDBNull(8) ? null : reader.GetString(8),
          ["revertsChangeSetId"] = reader.IsDBNull(9) ? null : reader.GetString(9),
          ["derivations"] = JsonNode.Parse(reader.GetString(10)),
          ["createdAt"] = reader.GetString(11),
          ["changeCount"] = reader.GetInt32(12),
        });
      }
    }

    // The photos and people of all the sets in one read, through the index of each set's entries. A split names the
    // photo it made in its reason: that photo is one of the set's photos too, so what it derives is made for it.
    var items = sets.OfType<JsonObject>().ToDictionary(set => set["changeSetId"]!.GetValue<string>(), _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
    var people = items.Keys.ToDictionary(id => id, _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
    if (items.Count > 0)
    {
      var entries = ctx.Command("""
          SELECT change_set_id, minnex_item_id, person_id,
                 CASE WHEN reason IS NOT NULL THEN json_extract(reason, '$.split.newMinnexItemId') END,
                 CASE WHEN reason IS NOT NULL THEN json_extract(reason, '$.separate.restored') END
          FROM intent_changes
          WHERE change_set_id IN (SELECT value FROM json_each($ids)) AND (minnex_item_id IS NOT NULL OR person_id IS NOT NULL);
          """);
      entries.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(items.Keys));
      using var reader = entries.ExecuteReader();
      while (reader.Read())
      {
        var id = reader.GetString(0);
        if (!reader.IsDBNull(1))
        {
          items[id].Add(reader.GetString(1));
        }

        if (!reader.IsDBNull(2))
        {
          people[id].Add(reader.GetString(2));
        }

        if (!reader.IsDBNull(3) && reader.GetValue(3) is string made)
        {
          items[id].Add(made);
        }

        if (!reader.IsDBNull(4) && reader.GetValue(4) is string restoredJson && JsonNode.Parse(restoredJson) is JsonArray restoredIds)
        {
          foreach (var restored in restoredIds)
          {
            if (restored?.GetValue<string>() is { } restoredId)
            {
              items[id].Add(restoredId);
            }
          }
        }
      }
    }

    foreach (var set in sets.OfType<JsonObject>())
    {
      var id = set["changeSetId"]!.GetValue<string>();
      set["minnexItemIds"] = Listed(items[id], idsCap);
      set["minnexItemCount"] = items[id].Count;
      set["personIds"] = Listed(people[id], idsCap);
      set["personCount"] = people[id].Count;
    }

    return new JsonObject { ["cursor"] = next, ["changeSets"] = sets };
  }

  /// <summary>The ids in order, the first <paramref name="cap"/> of them when there is a cap.</summary>
  private static JsonArray Listed(HashSet<string> ids, int? cap)
  {
    var ordered = ids.Order(StringComparer.Ordinal);
    return new JsonArray((cap is { } most ? ordered.Take(most) : ordered).Select(id => (JsonNode?)id).ToArray());
  }

  private T Read<T>(Func<IntentSqlContext, T> query)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var ctx = new IntentSqlContext(connection);
    return query(ctx);
  }

  private static void CheckEnvelope(IntentCommandRequest request)
  {
    if (!IntentSurface.All.Contains(request.Surface))
    {
      throw new IntentValidationException("surface", $"'{request.Surface}' is not a surface: one of {string.Join(", ", IntentSurface.All.Order(StringComparer.Ordinal))}.");
    }

    if (!IntentActor.IsKnown(request.Origin))
    {
      throw new IntentValidationException("origin", $"'{request.Origin}' is not an origin.");
    }

    if (request.Targets.Count > MaxTargets)
    {
      throw new IntentValidationException("targets", $"A command takes at most {MaxTargets:N0} targets.");
    }

    for (var index = 0; index < request.Targets.Count; index++)
    {
      if (string.IsNullOrWhiteSpace(request.Targets[index]) || request.Targets[index].Length > MaxIdLength)
      {
        throw new IntentValidationException(IntentCommandContext.TargetField(index), "A target is a non-empty id.");
      }
    }

    foreach (var (field, value) in new[] { ("group", request.Group), ("session", request.Session) })
    {
      if (value is not null && (value.Length == 0 || value.Length > MaxIdLength))
      {
        throw new IntentValidationException(field, $"{field} is an id of 1 to {MaxIdLength} characters.");
      }
    }

    if (request.Label is { Length: > 500 })
    {
      throw new IntentValidationException("label", "label can be at most 500 characters.");
    }
  }
}

/// <summary>The request a command runs with after its work before the write turn, and what takes that work back when the command fails.</summary>
internal sealed record IntentPrepared(IntentCommandRequest Request, Action? Discard = null);

internal delegate IntentPrepared IntentCommandPrepare(IntentCommandRequest request, IntentServices services);

/// <summary>The engine commands (engine contract 4.3) and the action of the user-intent catalogue each records.</summary>
internal static class IntentCommandCatalog
{
  internal sealed record Entry(string Command, string Action, IntentCommandHandler? Handler, Func<IntentCommandContext, IntentRevertSummary>? Revert = null, IntentCommandPrepare? Prepare = null);

  private static readonly Dictionary<string, Entry> Commands = new Entry[]
  {
    new("setCaptureTime", "time.set", IntentItemCommands.SetCaptureTime),
    new("setCaptureDate", "time.set_date_only", IntentItemCommands.SetCaptureDate),
    new("setRoughDate", "time.set_rough", IntentItemCommands.SetRoughDate),
    new("keepDateOnly", "time.keep_date_only", IntentItemCommands.KeepDateOnly),
    new("rejectCopyTime", "time.reject_look_alike", IntentItemCommands.RejectCopyTime),
    new("clearCaptureTime", "time.clear", IntentItemCommands.ClearCaptureTime),
    new("setPlace", "place.set", IntentItemCommands.SetPlace),
    new("clearPlace", "place.clear", IntentItemCommands.ClearPlace),
    new("rejectInferredPlace", "place.reject_inferred", IntentItemCommands.RejectInferredPlace),
    new("setRoutePosition", "route.place", IntentRouteCommands.SetRoutePosition),
    new("keepRoutePosition", "route.keep", IntentRouteCommands.KeepRoutePosition),
    new("leaveOutOfActivity", "route.exclude", IntentRouteCommands.LeaveOutOfActivity),
    new("restoreActivityItems", "route.clear_exclusions", IntentRouteCommands.RestoreActivityItems),
    new("showFileCopy", "copies.show", IntentItemCommands.ShowFileCopy),
    new("setFileCopyAside", "copies.set_aside", IntentItemCommands.SetFileCopyAside),
    new("markFileCopyEdit", "copies.mark_edit", IntentItemCommands.MarkFileCopyEdit),
    new("splitFileCopy", "copies.split", IntentItemCommands.SplitFileCopy),
    new("joinFileCopy", "copies.join", IntentItemCommands.JoinFileCopy),
    new("minnexItems.addCopies", "copies.add", IntentItemCommands.AddCopies),
    new("chooseStackCover", "stack.choose_cover", IntentItemCommands.ChooseStackCover),
    new("clearStackCover", "stack.library_chooses", IntentItemCommands.ClearStackCover),
    new("setTitle", "title.set", IntentItemCommands.SetTitle),
    new("setCaption", "caption.set", IntentItemCommands.SetCaption),
    new("addKeyword", "keyword.add", IntentItemCommands.AddKeyword),
    new("removeKeyword", "keyword.remove", IntentItemCommands.RemoveKeyword),
    new("rejectAiKeyword", "keyword.take_away", IntentItemCommands.RejectAiKeyword),
    new("restoreAiKeywords", "keyword.put_back", IntentItemCommands.RestoreAiKeywords),
    new("turn", "turn.set", IntentItemCommands.Turn),
    new("setSensitivity", "sensitive.set", IntentItemCommands.SetSensitivity),
    new("clearSensitivity", "sensitive.use_classifier", IntentItemCommands.ClearSensitivity),
    new("leaveForNow", "tidy.defer", IntentItemCommands.LeaveForNow),
    new("takeUpAgain", "tidy.take_up", IntentItemCommands.TakeUpAgain),
    new("leaveOut", "export.leave_out", IntentItemCommands.LeaveOut),
    new("keepIn", "export.keep_in", IntentItemCommands.KeepIn),
    new("favorite", "favorite.set", IntentItemCommands.Favorite),
    new("unfavorite", "favorite.remove", IntentItemCommands.Unfavorite),
    new("markCollage", "collage.mark", IntentItemCommands.MarkCollage),
    new("unmarkCollage", "collage.unmark", IntentItemCommands.UnmarkCollage),
    new("markNotCollage", "collage.reject", IntentItemCommands.MarkNotCollage),
    new("markScan", "scan.mark", IntentItemCommands.MarkScan),
    new("unmarkScan", "scan.unmark", IntentItemCommands.UnmarkScan),
    new("markNotScan", "scan.reject", IntentItemCommands.MarkNotScan),
    new("albums.create", "album.create", IntentAlbumCommands.Create),
    new("albums.update", "album.update", IntentAlbumCommands.Update),
    new("albums.addItems", "album.add_items", IntentAlbumCommands.AddItemsCommand),
    new("albums.removeItems", "album.remove_items", IntentAlbumCommands.RemoveItems),
    new("albums.delete", "album.delete", IntentAlbumCommands.Delete),
    new(ImportedAlbums.RemoveCommand, "album.remove_imported", ImportedAlbums.RemoveUnmodified),
    new("albumFolders.create", "album_folder.create", IntentAlbumCommands.CreateFolder),
    new("albumFolders.update", "album_folder.update", IntentAlbumCommands.UpdateFolder),
    new("albumFolders.delete", "album_folder.delete", IntentAlbumCommands.DeleteFolder),
    new("people.create", "person.create", IntentPeopleCommands.Create),
    new("people.update", "person.set_field", IntentPeopleCommands.Update),
    new("people.setMe", "setting.set", IntentPeopleCommands.SetMe),
    new("people.clearMe", "setting.set", IntentPeopleCommands.ClearMe),
    new("people.merge", "person.merge", IntentPeopleCommands.Merge),
    new("people.rejectSame", "person.reject_same", IntentPeopleCommands.RejectSame),
    new("people.remove", "person.remove", IntentPeopleCommands.Remove),
    new("people.makePet", "pet.make", IntentPetCommands.MakePet),
    new("pets.create", "pet.create", IntentPetCommands.Create),
    new("pets.makePerson", "pet.unmake", IntentPetCommands.MakePerson),
    new("pets.addPhotos", "pet.add_photos", IntentPetCommands.AddPhotos),
    new("pets.removePhotos", "pet.remove_photos", IntentPetCommands.RemovePhotos),

    new("links.add", "link.set", IntentPeopleCommands.AddLink),
    new("links.remove", "link.remove", IntentPeopleCommands.RemoveLink),
    new("links.rejectSuggestion", "link.reject", IntentPeopleCommands.RejectLinkSuggestion),
    new("circles.rejectOffer", "person.reject_offer", IntentPeopleCommands.RejectCircleOffer),
    new("people.rejectContactOffer", "person.reject_offer", IntentPeopleCommands.RejectContactOffer),
    new("dates.add", "date.add", IntentPeopleCommands.AddDate),
    new("dates.remove", "date.remove", IntentPeopleCommands.RemoveDate),
    new("homes.add", "home.save", IntentPlaceCommands.AddHome),
    new("homes.update", "home.save", IntentPlaceCommands.UpdateHome),
    new("homes.remove", "home.remove", IntentPlaceCommands.RemoveHome),
    new("homes.rejectMember", "home.reject_member", IntentPlaceCommands.RejectHomeMember),
    new("workplaces.add", "workplace.save", IntentPlaceCommands.AddWorkplace),
    new("workplaces.update", "workplace.save", IntentPlaceCommands.UpdateWorkplace),
    new("workplaces.remove", "workplace.remove", IntentPlaceCommands.RemoveWorkplace),
    new("venues.add", "user_place.create", IntentPlaceCommands.AddVenue),
    new("venues.update", "user_place.update", IntentPlaceCommands.UpdateVenue),
    new("venues.remove", "user_place.remove", IntentPlaceCommands.RemoveVenue),
    new("places.dismissSuggestion", "recurring_place.dismiss", IntentPlaceCommands.DismissRecurringPlace),
    new("faces.assign", "face.answer", IntentFaceCommands.Assign),
    new("faces.takeAway", "face.reject_person", IntentFaceCommands.TakeAway),
    new("faces.markNotFace", "face.answer", IntentFaceCommands.MarkNotFace),
    new("faces.markStranger", "face.answer", IntentFaceCommands.MarkStranger),
    new("faces.markKnown", "face.ask_again", IntentFaceCommands.MarkKnown),
    new("faces.keepApart", "face.keep_apart", IntentFaceCommands.KeepApart),
    new("faces.nameGroup", "face.answer", IntentFaceCommands.NameGroup),
    new("faces.draw", "face.draw", IntentFaceCommands.Draw),
    new("setPersonHidden", "person.set_field", IntentFaceCommands.SetPersonHidden),
    new("settings.set", "setting.set", IntentSettings.Set),
    new("schoolCalendar.import", "school_calendar.import", IntentSchoolCalendar.Import),
    new("schoolCalendar.setBreaks", "school_calendar.set_breaks", IntentSchoolCalendar.SetBreaks),
    new("derivatives.create", "derivative.create", IntentDerivativeCommands.Create, Prepare: IntentDerivativeCommands.PrepareCreate),
    new("derivatives.keepStudio", "derivative.create", IntentDerivativeCommands.KeepStudio, Prepare: IntentDerivativeCommands.PrepareKeepStudio),
    new("derivatives.delete", "derivative.delete", IntentDerivativeCommands.Delete),
    new("undo", "revert", null, IntentUndo.Undo),
    new("putBack", "revert", null, IntentUndo.PutBack),
  }.ToDictionary(entry => entry.Command, StringComparer.Ordinal);

  public static Entry? Find(string command) => Commands.GetValueOrDefault(command);

  public static IEnumerable<string> Names => Commands.Keys;
}
