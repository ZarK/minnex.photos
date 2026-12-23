namespace Minnex.Photos.Sidecar;

/// <summary>
/// Where the current value of each intent key lives. A key's target kind and field name select
/// the store; list fields (<c>keyword:beach</c>) share one store per list.
/// </summary>
internal static class IntentStoreRegistry
{
  private static readonly IntentColumnKind Text = IntentColumnKind.Text;
  private static readonly IntentColumnKind Integer = IntentColumnKind.Integer;
  private static readonly IntentColumnKind Real = IntentColumnKind.Real;
  private static readonly IntentColumnKind Boolean = IntentColumnKind.Boolean;
  private static readonly IntentColumnKind Json = IntentColumnKind.Json;

  private static readonly Func<IntentKey, string> TargetId = key => key.TargetId;
  private static readonly Func<IntentKey, string> TargetId2 = key => key.TargetId2 ?? throw new InvalidOperationException($"Intent key {key.TargetKind}/{key.Field} needs a second id.");
  private static readonly Func<IntentKey, string> Element = key => key.FieldElement;
  private static readonly Func<IntentWriteContext, object?> Now = ctx => ctx.Now;

  private static readonly IntentColumn[] Location = { new("latitude", "lat", Real), new("longitude", "lon", Real) };

  private static readonly Dictionary<(string TargetKind, string FieldName), IIntentValueStore> Stores = Build();

  /// <summary>Entity tables by target kind; each field of the entity is one key.</summary>
  public static readonly IReadOnlyDictionary<string, IntentEntityStore> Entities = new Dictionary<string, IntentEntityStore>(StringComparer.Ordinal)
  {
    [IntentTargetKind.Person] = new(
        "persons",
        new[]
        {
          Scalar("name", "name", Text), Scalar("sex", "sex", Text), Scalar("born", "born", Text), Scalar("died", "died", Text),
          Scalar("favourite", "favourite", Boolean), Scalar("hidden", "hidden", Boolean), Scalar("state", "state", Text),
          Scalar("merged_into", "merged_into_person_id", Text), Scalar("portrait", "portrait_face_id", Text),
          Scalar("kind", "kind", Text), Scalar("species", "species", Text), Scalar("cover", "cover_minnex_item_id", Text),
        },
        new (string, Func<IntentWriteContext, object?>)[] { ("created_by", ctx => ctx.Origin switch { IntentActor.Migration => "migration", IntentActor.Engine => "embedded_name", _ => "user" }) }),
    [IntentTargetKind.Home] = new(
        "homes",
        new[]
        {
          Scalar("kind", "kind", Text), Scalar("label", "label", Text), ("location", Location, false),
          Scalar("radius", "radius_m", Real), Scalar("state", "state", Text),
        }),
    [IntentTargetKind.HomeStay] = new(
        "home_stays",
        new[]
        {
          Scalar("home", "home_id", Text), Scalar("person", "person_id", Text), Scalar("from", "from_month", Text),
          Scalar("to", "to_month", Text), Scalar("state", "state", Text),
        }),
    [IntentTargetKind.Workplace] = new(
        "workplaces",
        new[] { Scalar("name", "name", Text), Scalar("type", "type", Text), Scalar("state", "state", Text) }),
    [IntentTargetKind.WorkplaceSite] = new(
        "workplace_sites",
        new[]
        {
          Scalar("workplace", "workplace_id", Text), ("location", Location, false), Scalar("radius", "radius_m", Real),
          Scalar("label", "label", Text), Scalar("kind", "kind", Text), Scalar("state", "state", Text),
        }),
    [IntentTargetKind.WorkplaceStint] = new(
        "workplace_stints",
        new[]
        {
          Scalar("workplace", "workplace_id", Text), Scalar("person", "person_id", Text), Scalar("from", "from_month", Text),
          Scalar("to", "to_month", Text), Scalar("state", "state", Text),
        }),
    [IntentTargetKind.UserPlace] = new(
        "user_places",
        new[]
        {
          Scalar("name", "name", Text), Scalar("kind", "kind", Text), ("location", Location, false), Scalar("radius", "radius_m", Real),
          Scalar("address", "address", Text), Scalar("town", "town", Text), Scalar("country", "country", Text),
          Scalar("created_from", "created_from", Text), Scalar("state", "state", Text),
        }),
    [IntentTargetKind.Album] = new(
        "albums",
        new[]
        {
          Scalar("name", "name", Text), Scalar("folder", "folder_id", Text), Scalar("position", "position", Integer), Scalar("kind", "kind", Text),
          Scalar("query", "query", Json), Scalar("distance", "distance", Json), Scalar("group_by", "group_by", Text), Scalar("layout", "layout", Text), Scalar("sort", "sort", Text), Scalar("sort_direction", "sort_direction", Text),
          Scalar("state", "state", Text), Scalar("source", "source", Text), Scalar("apple_uuid", "apple_uuid", Text),
        }),
    [IntentTargetKind.Derivative] = new(
        DerivativeStore.Table,
        new[]
        {
          Scalar("item", "minnex_item_id", Text), Scalar("kind", "kind", Text), Scalar("recipe", "recipe", Json), Scalar("source", "source", Json),
          Scalar("generated", "generated", Boolean), Scalar("file", "file_path", Text), Scalar("width", "width", Integer), Scalar("height", "height", Integer),
          Scalar("format", "format", Text), Scalar("bytes", "bytes", Integer), Scalar("sha256", "sha256", Text), Scalar("state", "state", Text),
        }),
    [IntentTargetKind.AlbumFolder] = new(
        "album_folders",
        new[]
        {
          Scalar("name", "name", Text), Scalar("parent", "parent_id", Text), Scalar("position", "position", Integer), Scalar("state", "state", Text),
          Scalar("source", "source", Text), Scalar("apple_uuid", "apple_uuid", Text),
        }),
  };

  /// <summary>The store of a key; unknown keys are an engine error.</summary>
  public static IIntentValueStore For(IntentKey key)
  {
    if (Entities.TryGetValue(key.TargetKind, out var entity) && entity.FieldNames.Contains(key.Field))
    {
      return entity.Field(key.Field);
    }

    return Stores.TryGetValue((key.TargetKind, key.FieldName), out var store)
        ? store
        : throw new InvalidOperationException($"No intent store holds {key.TargetKind}/{key.Field}.");
  }

  private static (string Field, IReadOnlyList<IntentColumn> Columns, bool Scalar) Scalar(string field, string column, IntentColumnKind kind) =>
      (field, new[] { new IntentColumn(column, field, kind) }, true);

  private static Dictionary<(string, string), IIntentValueStore> Build()
  {
    var minnexItem = new[] { ("minnex_item_id", TargetId) };
    var stores = new Dictionary<(string, string), IIntentValueStore>
    {
      [(IntentTargetKind.MinnexItem, "capture_time")] = new IntentRowStore(
          "item_capture_time_intent",
          minnexItem,
          new IntentColumn[]
          {
            new("kind", "kind", Text), new("local_datetime", "localDateTime", Text), new("date", "date", Text),
            new("precision", "precision", Text), new("year", "year", Integer), new("month", "month", Integer),
            new("season", "season", Text), new("year_from", "yearFrom", Integer), new("year_to", "yearTo", Integer),
            new("how", "how", Text), new("hint", "hint", Text), new("source_minnex_item_id", "sourceMinnexItemId", Text),
            new("source_file_copy_id", "sourceFileCopyId", Text), new("age_person_id", "agePersonId", Text),
            new("age_months", "ageMonths", Integer), new("age_birth_value", "ageBirthValue", Text),
            new("moved_by_minutes", "movedByMinutes", Integer), new("sort_order", "sortOrder", Integer),
          }),
      [(IntentTargetKind.MinnexItem, "time_rejection")] = new IntentRowStore(
          "item_time_rejections",
          minnexItem,
          new IntentColumn[] { new("rejected_source_minnex_item_id", "sourceMinnexItemId", Text), new("rejected_value", "value", Text) }),
      [(IntentTargetKind.MinnexItem, "place")] = new IntentRowStore(
          "item_place_intent",
          minnexItem,
          new IntentColumn[]
          {
            new("latitude", "lat", Real), new("longitude", "lon", Real), new("place_id", "placeId", Text),
            new("user_place_id", "userPlaceId", Text), new("address", "address", Text), new("how", "how", Text),
            new("evidence_minnex_item_ids", "evidence", Json), new("source_file_copy_id", "sourceFileCopyId", Text),
            new("radius_m", "radius", Real), new("area_label", "label", Text),
          }),
      [(IntentTargetKind.MinnexItem, "place_rejection")] = new IntentRowStore(
          "item_place_rejections",
          minnexItem,
          new IntentColumn[] { new("rejected_source", "source", Text), new("rejected_latitude", "lat", Real), new("rejected_longitude", "lon", Real) }),
      [(IntentTargetKind.MinnexItem, IntentRouteCommands.PlacementField)] = new IntentRowStore(
          "item_route_intent",
          minnexItem,
          new IntentColumn[]
          {
            new("activity_id", "activityId", Text), new("route_seconds", "routeSeconds", Real), new("latitude", "lat", Real),
            new("longitude", "lon", Real), new("distance_km", "km", Real), new("elevation_m", "elevation", Integer),
            new("clock_shift_minutes", "clockShiftMinutes", Real),
          },
          fixedColumns: new (string, object)[] { ("kind", "placed") }),
      [(IntentTargetKind.MinnexItem, IntentRouteCommands.ExclusionField)] = new IntentRowStore(
          "item_route_intent",
          new[] { ("minnex_item_id", TargetId), ("activity_id", Element) },
          Array.Empty<IntentColumn>(),
          fixedColumns: new (string, object)[] { ("kind", "excluded") }),
      [(IntentTargetKind.MinnexItem, "title")] = TextStore(),
      [(IntentTargetKind.MinnexItem, "caption")] = TextStore(),
      [(IntentTargetKind.MinnexItem, "keyword")] = new IntentRowStore(
          "media_keywords",
          new[] { ("minnex_item_id", TargetId), ("keyword_key", Element) },
          new IntentColumn[] { new("keyword", "word", Text), new("removed_by_user", "takenAway", Boolean), new("concept_id", "conceptId", Text) },
          fixedColumns: new (string, object)[] { ("source", "user") }),
      [(IntentTargetKind.MinnexItem, "sensitivity")] = new IntentRowStore(
          "sensitive_content_overrides",
          minnexItem,
          new IntentColumn[] { new("override_state", "state", Text), new("classifier_state_at_override", "classifierState", Text), new("level_at_override", "level", Text) },
          insertColumns: new[] { ("created_at", Now) },
          updateColumns: new[] { ("updated_at", Now) }),
      [(IntentTargetKind.MinnexItem, "export")] = new IntentRowStore(
          "item_export_intent",
          minnexItem,
          Array.Empty<IntentColumn>()),
      [(IntentTargetKind.MinnexItem, "favorite")] = new IntentRowStore(
          "item_favorite_intent",
          minnexItem,
          Array.Empty<IntentColumn>()),
      // A photo the user marked as a collage: one row while it is one.
      [(IntentTargetKind.MinnexItem, "collage")] = new IntentRowStore(
          "item_collage_intent",
          minnexItem,
          Array.Empty<IntentColumn>()),
      // A photo the user said is not a collage: it is not offered as one again.
      [(IntentTargetKind.MinnexItem, "collage_rejection")] = new IntentRowStore(
          "item_collage_rejections",
          minnexItem,
          Array.Empty<IntentColumn>()),
      // A photo the user marked as a scanned print or film scan.
      [(IntentTargetKind.MinnexItem, "scan")] = new IntentRowStore(
          "item_scan_intent",
          minnexItem,
          Array.Empty<IntentColumn>()),
      // A photo the user marked as not a scan, overriding automatic scanner detection.
      [(IntentTargetKind.MinnexItem, "scan_rejection")] = new IntentRowStore(
          "item_scan_rejections",
          minnexItem,
          Array.Empty<IntentColumn>()),
      [(IntentTargetKind.MinnexItem, "deferral")] = new IntentRowStore(
          "item_deferrals",
          new[] { ("minnex_item_id", TargetId), ("room", Element) },
          Array.Empty<IntentColumn>(),
          insertColumns: new[] { ("deferred_at", Now) }),
      [(IntentTargetKind.MinnexItem, "stack_cover")] = new IntentRowStore(
          "stack_cover_choices",
          minnexItem,
          new IntentColumn[] { new("stack_id_at_choice", "stackId", Text) }),
      [(IntentTargetKind.MinnexItem, "canonical_copy")] = new IntentRowStore(
          "minnex_item_canonical_choices",
          minnexItem,
          new IntentColumn[] { new("file_copy_id", "fileCopyId", Text) }),
      [(IntentTargetKind.FileCopy, "set_aside")] = IntentFileCopyStore.SetAside,
      [(IntentTargetKind.FileCopy, "quarter_turns")] = IntentFileCopyStore.QuarterTurns,
      [(IntentTargetKind.FileCopy, "marked_edit")] = IntentFileCopyStore.MarkedEdit,
      [(IntentTargetKind.FileCopyPair, "decision")] = new IntentRowStore(
          "file_copy_pair_decisions",
          new[] { ("file_copy_a_id", TargetId), ("file_copy_b_id", TargetId2) },
          new IntentColumn[] { new("decision", "decision", Text), new("reason", "reason", Text) },
          updateColumns: new[] { ("decided_at", Now) }),
      [(IntentTargetKind.Album, "item")] = new IntentRowStore(
          "album_items",
          new[] { ("album_id", TargetId), ("minnex_item_id", TargetId2) },
          new IntentColumn[] { new("added_from", "addedFrom", Text) },
          insertColumns: new[] { ("added_at", Now) }),
      // A photo the user put with a pet. The person is the pet.
      [(IntentTargetKind.Person, "photo")] = new IntentRowStore(
          "pet_photos",
          new[] { ("pet_id", TargetId), ("minnex_item_id", TargetId2) },
          Array.Empty<IntentColumn>(),
          insertColumns: new[] { ("added_at", Now) }),
      [(IntentTargetKind.Person, "alias")] = new IntentRowStore(
          "person_aliases",
          new[] { ("person_id", TargetId), ("alias_key", Element) },
          new IntentColumn[] { new("alias", "alias", Text) }),
      [(IntentTargetKind.Person, "contact")] = new IntentRowStore(
          "person_contacts",
          new[] { ("person_id", TargetId), ("contact_key", Element) },
          // A link made before references were kept whole has the value {}: its reference is read from its key.
          new IntentColumn[] { new("contact_ref", "contactRef", Json, key => ContactRef.FromKey(key.FieldElement)?.ToJson() ?? new System.Text.Json.Nodes.JsonObject()) }),
      [(IntentTargetKind.Person, "offer_rejection")] = new IntentRowStore(
          "person_offer_rejections",
          new[] { ("person_id", TargetId), ("offer_key", Element) },
          Array.Empty<IntentColumn>()),
      [(IntentTargetKind.Person, "circle")] = new IntentRowStore(
          "person_circles",
          new[] { ("person_id", TargetId), ("circle_key", Element) },
          new IntentColumn[] { new("circle_name", "circle", Text) }),
      [(IntentTargetKind.PersonPair, "link")] = new IntentRowStore(
          "person_links",
          new[] { ("person_low_id", TargetId), ("person_high_id", TargetId2) },
          new IntentColumn[] { new("person_a_id", "a", Text), new("person_b_id", "b", Text), new("kind", "kind", Text), new("how", "how", Text), new("reason", "reason", Json) }),
      [(IntentTargetKind.PersonPair, "link_rejection")] = new IntentRowStore(
          "person_link_rejections",
          new[] { ("person_a_id", TargetId), ("person_b_id", TargetId2), ("kind", Element) },
          Array.Empty<IntentColumn>()),
      [(IntentTargetKind.PersonPair, "not_same")] = new IntentRowStore(
          "person_same_rejections",
          new[] { ("person_low_id", TargetId), ("person_high_id", TargetId2) },
          Array.Empty<IntentColumn>()),
      [(IntentTargetKind.PersonDate, "date")] = new IntentRowStore(
          "person_dates",
          new[] { ("id", TargetId) },
          new IntentColumn[]
          {
            new("person_id", "personId", Text), new("kind", "kind", Text), new("date", "date", Text), new("label", "label", Text),
            new("with_person_id", "withPersonId", Text),
          }),
      [(IntentTargetKind.Home, "member")] = new LegacyHomeMemberIntentStore(),
      [(IntentTargetKind.Home, "member_rejection")] = new IntentRowStore(
          "person_home_rejections",
          new[] { ("home_id", TargetId), ("person_id", TargetId2) },
          Array.Empty<IntentColumn>()),
      [(IntentTargetKind.RecurringPlaceDismissal, "dismissal")] = new IntentRowStore(
          "recurring_place_dismissals",
          new[] { ("id", TargetId) },
          new IntentColumn[] { new("latitude", "lat", Real), new("longitude", "lon", Real), new("radius_m", "radius", Real) }),
      [(IntentTargetKind.Face, "answer")] = FaceIntentStores.Answer,
      [(IntentTargetKind.Face, "rejection")] = FaceIntentStores.Rejection,
      [(IntentTargetKind.Face, "drawn")] = FaceIntentStores.DrawnFace,
      [(IntentTargetKind.FacePair, "apart")] = FaceIntentStores.Apart,
      [(IntentTargetKind.LibrarySetting, "value")] = new IntentRowStore(
          "library_settings",
          new[] { ("key", TargetId) },
          Array.Empty<IntentColumn>(),
          wholeValueColumn: "value",
          updateColumns: new[] { ("updated_at", Now) }),
    };
    return stores;

    static IntentRowStore TextStore() => new(
        "item_text_intent",
        new[] { ("minnex_item_id", TargetId), ("field", (Func<IntentKey, string>)(key => key.Field)) },
        new IntentColumn[] { new("value", "text", Text) });
  }

  /// <summary>
  /// Backward-compatible store for pre-migration <c>(home, homeId, personId, member)</c> rows left in
  /// <c>intent_changes</c>: maps reads and Undo/Revert writes onto the migrated <c>home_stay_member_</c> row in
  /// <c>home_stays</c> so undoing pre-upgrade home edits works cleanly without throwing.
  /// </summary>
  private sealed class LegacyHomeMemberIntentStore : IIntentValueStore
  {
    private static string StayId(IntentKey key) => $"home_stay_member_{key.TargetId}_{TargetId2(key)}";

    public string? Read(IntentSqlContext ctx, IntentKey key)
    {
      using var command = ctx.Command("SELECT from_month, to_month FROM home_stays WHERE id = $id AND state = 'active';");
      command.Parameters.AddWithValue("$id", StayId(key));
      using var reader = command.ExecuteReader();
      if (!reader.Read())
      {
        return null;
      }

      var node = new System.Text.Json.Nodes.JsonObject
      {
        ["child"] = false,
      };
      if (!reader.IsDBNull(0))
      {
        node["from"] = reader.GetString(0);
      }

      if (!reader.IsDBNull(1))
      {
        node["to"] = reader.GetString(1);
      }

      return node.ToJsonString();
    }

    public void Write(IntentWriteContext ctx, IntentKey key, string? value, string? setterChangeId, bool exists)
    {
      var stayId = StayId(key);
      if (value is null)
      {
        using var remove = ctx.Command("UPDATE home_stays SET state = 'removed', updated_at = $now WHERE id = $id;");
        remove.Parameters.AddWithValue("$id", stayId);
        remove.Parameters.AddWithValue("$now", ctx.Now);
        remove.ExecuteNonQuery();
        return;
      }

      var parsed = System.Text.Json.Nodes.JsonNode.Parse(value) as System.Text.Json.Nodes.JsonObject;
      var from = parsed?["from"]?.GetValue<string>();
      var to = parsed?["to"]?.GetValue<string>();
      using var upsert = ctx.Command("""
          INSERT INTO home_stays (id, home_id, person_id, from_month, to_month, state, created_at, updated_at)
          VALUES ($id, $homeId, $personId, $from, $to, 'active', $now, $now)
          ON CONFLICT(id) DO UPDATE SET
            home_id = excluded.home_id,
            person_id = excluded.person_id,
            from_month = excluded.from_month,
            to_month = excluded.to_month,
            state = 'active',
            updated_at = excluded.updated_at;
          """);
      upsert.Parameters.AddWithValue("$id", stayId);
      upsert.Parameters.AddWithValue("$homeId", key.TargetId);
      upsert.Parameters.AddWithValue("$personId", TargetId2(key));
      upsert.Parameters.AddWithValue("$from", (object?)from ?? DBNull.Value);
      upsert.Parameters.AddWithValue("$to", (object?)to ?? DBNull.Value);
      upsert.Parameters.AddWithValue("$now", ctx.Now);
      upsert.ExecuteNonQuery();
    }

    public string? Canonical(System.Text.Json.Nodes.JsonNode? value) => value?.ToJsonString();
  }
}
