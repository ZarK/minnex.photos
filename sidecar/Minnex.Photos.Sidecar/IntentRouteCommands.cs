using System.Globalization;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar.Stories;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Route intent (engine contract 4.3.2): a minnex item moved along a workout route by hand or kept
/// where the route puts it, "Not from this workout", and "Bring back". A hand placement stores the
/// route time the user chose as the fact; the position, distance along and elevation follow from it
/// and the route, and are kept as a cache. A placement and an exclusion of the same minnex item and
/// workout are kept apart.
/// </summary>
internal static class IntentRouteCommands
{
  /// <summary>The intent field of a hand placement along a route: at most one per minnex item.</summary>
  public const string PlacementField = "route_placement";

  /// <summary>The intent list field of "Not from this workout": one element per workout.</summary>
  public const string ExclusionField = "route_exclusion";

  /// <summary>The reason kind of a hand placement kept where the route put the minnex item: its history line says so.</summary>
  public const string KeptReason = "route";

  /// <summary>
  /// <c>setRoutePosition</c> {activityId, routeSeconds, location?, km?, elevation?}: the minnex item
  /// is where the workout's route was at <c>routeSeconds</c> from its start. The item must be linked
  /// to the workout, and the time must lie inside the route's recording (60 s of grace).
  /// </summary>
  public static void SetRoutePosition(IntentCommandContext c)
  {
    c.Payload.AllowOnly("activityId", "routeSeconds", "location", "km", "elevation");
    var item = c.SingleMinnexItemTarget();
    var activityId = c.Payload.RequiredString("activityId", 200);
    var routeSeconds = c.Payload.OptionalNumber("routeSeconds", -86_400, 7 * 86_400)
        ?? throw new IntentValidationException(c.Payload.Field("routeSeconds"), "routeSeconds is required: the time along the route in seconds from the workout's start.");
    _ = c.Payload.OptionalLocation("location");
    _ = c.Payload.OptionalNumber("km", 0, 100_000);
    _ = c.Payload.OptionalNumber("elevation", -1_000, 10_000);
    var link = LinkOf(c, item.Id);
    if (link?.ActivityId != activityId)
    {
      throw new IntentValidationException(c.Payload.Field("activityId"), "The minnex item is not linked to that workout.");
    }

    var route = Route(c, activityId)
        ?? throw new IntentValidationException(c.Payload.Field("activityId"), "The workout has no route to place a photo on.");
    var position = route.At(routeSeconds);
    if (!position.Inside)
    {
      throw new IntentValidationException(c.Payload.Field("routeSeconds"), "The time lies outside the route's recording.");
    }

    var value = Placement(activityId, routeSeconds, position, Math.Round((routeSeconds - link.SecondsFromStart) / 60, 1));
    c.SetForItems(new[] { item }, PlacementField, value);
    c.Label = "Moved along the route";
    c.Write.Queue(IntentWriteKind.Route);
  }

  /// <summary>
  /// <c>keepRoutePosition</c> {activityId}: each target minnex item stays where the workout's route
  /// puts it now, at the route time of its link (with its camera's clock correction). It writes the
  /// hand placement a move along the route writes, read from the link here and not from the client,
  /// so a later clock correction no longer moves the item. The route must place each item: it is
  /// linked to the workout, not left out of it, has no place of its own and was taken inside the
  /// route's recording.
  /// </summary>
  public static void KeepRoutePosition(IntentCommandContext c)
  {
    c.Payload.AllowOnly("activityId");
    var items = c.MinnexItemTargets();
    var activityId = c.Payload.RequiredString("activityId", 200);
    var links = new Link[items.Count];
    for (var index = 0; index < items.Count; index++)
    {
      var field = IntentCommandContext.TargetField(index);
      var spot = RouteSpotOf(c, items[index].Id);
      if (spot?.Link.ActivityId != activityId)
      {
        throw new IntentValidationException(field, "The minnex item is not linked to that workout.");
      }

      if (spot.LeftOut)
      {
        throw new IntentValidationException(field, "The minnex item is left out of that workout.");
      }

      if (spot.PlaceOfItsOwn)
      {
        throw new IntentValidationException(field, "The minnex item has a place of its own, so the route does not place it.");
      }

      links[index] = spot.Link;
    }

    var route = Route(c, activityId)
        ?? throw new IntentValidationException(c.Payload.Field("activityId"), "The workout has no route to place a photo on.");
    var values = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
    for (var index = 0; index < items.Count; index++)
    {
      var routeSeconds = Math.Round(links[index].SecondsFromStart, 1);
      var position = route.At(routeSeconds);
      if (!position.Inside)
      {
        throw new IntentValidationException(IntentCommandContext.TargetField(index), "The minnex item was taken outside the route's recording.");
      }

      // Kept at the time of its link: no shift from it.
      values[items[index].Id] = Placement(activityId, routeSeconds, position, 0);
    }

    var changed = c.SetForItems(items, PlacementField, item => values[item.Id], new JsonObject { ["kind"] = KeptReason });
    c.Label = $"{IntentCommandContext.Count(changed, "photo", "photos")} kept where the route puts {(changed == 1 ? "it" : "them")}";
    c.Write.Queue(IntentWriteKind.Route);
  }

  /// <summary><c>leaveOutOfActivity</c> {activityId}: "Not from this workout" for each target minnex item linked to it.</summary>
  public static void LeaveOutOfActivity(IntentCommandContext c)
  {
    c.Payload.AllowOnly("activityId");
    var items = c.MinnexItemTargets();
    var activityId = c.Payload.RequiredString("activityId", 200);
    for (var index = 0; index < items.Count; index++)
    {
      if (LinkOf(c, items[index].Id)?.ActivityId != activityId)
      {
        throw new IntentValidationException(IntentCommandContext.TargetField(index), "The minnex item is not linked to that workout.");
      }
    }

    var changed = c.SetForItems(items, $"{ExclusionField}:{activityId}", new JsonObject());
    c.Label = $"{IntentCommandContext.Count(changed, "photo", "photos")} left out of the workout";
    c.Write.Queue(IntentWriteKind.Route);
  }

  /// <summary><c>restoreActivityItems</c>: "Bring back" every minnex item left out of the target workout.</summary>
  public static void RestoreActivityItems(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    c.RequireTargetCount(1, "a workout");
    var activityId = c.Targets[0];
    var exists = c.Write.Command("SELECT EXISTS (SELECT 1 FROM activities WHERE id = $id);");
    exists.Parameters.AddWithValue("$id", activityId);
    if (Convert.ToInt64(exists.ExecuteScalar(), CultureInfo.InvariantCulture) != 1)
    {
      throw new IntentValidationException(IntentCommandContext.TargetField(0), $"No workout '{activityId}' exists.");
    }

    var command = c.Write.Command("SELECT minnex_item_id FROM item_route_intent WHERE activity_id = $id AND kind = 'excluded' ORDER BY minnex_item_id;");
    command.Parameters.AddWithValue("$id", activityId);
    var itemIds = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        itemIds.Add(reader.GetString(0));
      }
    }

    var items = itemIds.Select(id => c.Services.Targets.FindMinnexItem(c.Write, id)).Where(item => item is not null).Select(item => item!).DistinctBy(item => item.Id).ToArray();
    var changed = c.SetForItems(items, $"{ExclusionField}:{activityId}", (JsonNode?)null);
    c.Label = $"{IntentCommandContext.Count(changed, "photo", "photos")} brought back to the workout";
    c.Write.Queue(IntentWriteKind.Route);
  }

  /// <summary>The value of a hand placement: the route time, and the position, distance along and elevation there.</summary>
  private static JsonObject Placement(string activityId, double routeSeconds, RoutePosition position, double clockShiftMinutes) => new()
  {
    ["activityId"] = activityId,
    ["routeSeconds"] = Math.Round(routeSeconds, 1),
    ["lat"] = Math.Round(position.Position.Latitude, 5),
    ["lon"] = Math.Round(position.Position.Longitude, 5),
    ["km"] = Math.Round(position.KmAlong, 2),
    ["elevation"] = position.Elevation,
    ["clockShiftMinutes"] = clockShiftMinutes,
  };

  private sealed record Link(string ActivityId, double SecondsFromStart);

  /// <summary>A minnex item's link, whether the user left it out of that workout, and whether it has a place of its own.</summary>
  private sealed record RouteSpot(Link Link, bool LeftOut, bool PlaceOfItsOwn);

  private static Link? LinkOf(IntentCommandContext c, string minnexItemId)
  {
    var command = c.Write.Command("SELECT activity_id, seconds_from_start FROM activity_links WHERE minnex_item_id = $id;");
    command.Parameters.AddWithValue("$id", minnexItemId);
    using var reader = command.ExecuteReader();
    return reader.Read() ? new Link(reader.GetString(0), reader.GetDouble(1)) : null;
  }

  /// <summary>
  /// The link of a minnex item with what keeps the route from placing it, read from the intent as it
  /// is now: left out of the workout, or a place of its own (a place the user gave, its own GPS, or a
  /// hand placement along a route).
  /// </summary>
  private static RouteSpot? RouteSpotOf(IntentCommandContext c, string minnexItemId)
  {
    var command = c.Write.Command("""
        SELECT l.activity_id, l.seconds_from_start,
               EXISTS (SELECT 1 FROM item_route_intent AS x WHERE x.minnex_item_id = l.minnex_item_id AND x.kind = 'excluded' AND x.activity_id = l.activity_id),
               (m.latitude IS NOT NULL AND m.longitude IS NOT NULL AND NOT (m.latitude = 0 AND m.longitude = 0))
                 OR EXISTS (SELECT 1 FROM item_place_intent AS p WHERE p.minnex_item_id = l.minnex_item_id)
                 OR EXISTS (SELECT 1 FROM item_route_intent AS h WHERE h.minnex_item_id = l.minnex_item_id AND h.kind = 'placed')
        FROM activity_links AS l JOIN minnex_items AS m ON m.id = l.minnex_item_id
        WHERE l.minnex_item_id = $id;
        """);
    command.Parameters.AddWithValue("$id", minnexItemId);
    using var reader = command.ExecuteReader();
    return reader.Read() ? new RouteSpot(new Link(reader.GetString(0), reader.GetDouble(1)), reader.GetInt64(2) == 1, reader.GetInt64(3) == 1) : null;
  }

  private static WorkoutRoute? Route(IntentCommandContext c, string activityId)
  {
    var command = c.Write.Command("SELECT route_full FROM activities WHERE id = $id AND has_route = 1;");
    command.Parameters.AddWithValue("$id", activityId);
    return command.ExecuteScalar() is byte[] blob && WorkoutRouteBlob.Decode(blob) is { Count: >= 2 } points ? new WorkoutRoute(points) : null;
  }
}
