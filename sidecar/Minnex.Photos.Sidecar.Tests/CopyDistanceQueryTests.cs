using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Minnex.Node.Runtime;
using Minnex.Photos.Sidecar;

/// <summary>
/// End-to-end HTTP query tests for <c>POST /api/app/query</c> with <c>distance</c>: picture distance, capture-time
/// offset vs clock-time and date/month period rules, own-position haversine distance (excluding inferred places),
/// validation error codes/fields, 409 unavailable responses, intersections with selections/scope/search, and
/// <see cref="MapPointIndex.Snapshot.OrdinalsWithin"/> boundary cases (dateline wrap and near-pole).
/// </summary>
internal static class CopyDistanceQueryTests
{
  public static async Task RunAsync()
  {
    MapPointIndexOrdinalsWithinHandlesDatelineAndPoles();
    await QueryDistanceRulesAndIntersectionsAsync();
    Console.WriteLine("CopyDistanceQueryTests passed.");
  }

  private static void MapPointIndexOrdinalsWithinHandlesDatelineAndPoles()
  {
    // Dateline wrap: 179.999 E and -179.999 W at equator are ~222 m apart.
    var snapshot = MapPointIndex.Snapshot.From(
        new (int Ordinal, double Latitude, double Longitude, bool Inferred, string? PlaceId)[]
        {
          (1, 0.0, 179.999, false, null),
          (2, 0.0, -179.999, false, null),
          (3, 0.0, -179.990, false, null), // ~1.22 km from (0, 179.999)
          (4, 0.0, 179.999, true, null),   // inferred at identical point: must never match
          (5, 89.999, 10.0, false, null),  // near north pole (clamped to WebMercator.MaxLatitude)
          (6, 89.999, -170.0, false, null),
        },
        Array.Empty<MapPlace>());

    var acrossDateline = snapshot.OrdinalsWithin(0.0, 179.999, 300.0);
    Require(acrossDateline.Contains(1) && acrossDateline.Contains(2) && !acrossDateline.Contains(3) && !acrossDateline.Contains(4),
        $"Dateline wrap should include own points 1 and 2 and exclude far point 3 and inferred point 4; got [{string.Join(", ", acrossDateline)}].");

    var nearPole = snapshot.OrdinalsWithin(85.05, 10.0, 1_200_000.0);
    Require(nearPole.Contains(5) && nearPole.Contains(6),
        $"Near-pole radius covering pole should scan all longitudes and include 5 and 6; got [{string.Join(", ", nearPole)}].");
  }

  private static async Task QueryDistanceRulesAndIntersectionsAsync()
  {
    await using var library = new LibraryViewTestLibrary();

    // Oslo Opera House: 59.9075, 10.7531.
    // ~300 m north: 59.9102, 10.7531 (~300.2 m).
    // ~600 m north: 59.9129, 10.7531 (~600.4 m).
    var anchor = library.AddItem("anchor", "2024/anchor.jpg", "2024-06-15T12:00:00", precision: "datetime", latitude: 59.9075, longitude: 10.7531);
    var closeNearTimeNearPos = library.AddItem("close1", "2024/close1.jpg", "2024-06-15T12:30:00", precision: "datetime", latitude: 59.9102, longitude: 10.7531);
    var closeAt61Min = library.AddItem("time61", "2024/time61.jpg", "2024-06-15T13:01:00", precision: "datetime", latitude: 59.9075, longitude: 10.7531);
    var closeUtcOffset = library.AddItem("utc1030", "2024/utc1030.jpg", "2024-06-15T10:30:00", precision: "datetime", latitude: 59.9075, longitude: 10.7531);
    var closeNoOffset = library.AddItem("nooff1200", "2024/nooff1200.jpg", "2024-06-15T12:00:00", precision: "datetime", latitude: 59.9075, longitude: 10.7531);
    var closeDateOnly = library.AddItem("dateonly", "2024/dateonly.jpg", "2024-06-15T00:00:00", precision: "date", latitude: 59.9075, longitude: 10.7531);
    var closeMonthOnly = library.AddItem("monthonly", "2024/monthonly.jpg", "2024-06-01T00:00:00", precision: "month", latitude: 59.9075, longitude: 10.7531);
    var closeAt600m = library.AddItem("pos600", "2024/pos600.jpg", "2024-06-15T12:10:00", precision: "datetime", latitude: 59.9129, longitude: 10.7531);
    var closeInferredPos = library.AddItem("inferred", "2024/inferred.jpg", "2024-06-15T12:10:00", precision: "datetime");
    var farPicture = library.AddItem("far", "2023/far.jpg", "2023-06-15T12:00:00", precision: "datetime", latitude: 59.9075, longitude: 10.7531);
    var noDescriptor = library.AddItem("nodesc", "2024/nodesc.jpg", "2024-06-15T12:00:00", precision: "datetime", latitude: 59.9075, longitude: 10.7531);
    var undated = library.AddItem("undated", "2024/undated.jpg", capturedAt: null);
    var unplaced = library.AddItem("unplaced", "2024/unplaced.jpg", "2024-06-15T12:00:00", precision: "datetime");
    var userTimeTarget = library.AddItem("usertime", "2024/usertime.jpg", "2020-01-01T00:00:00", precision: "datetime", latitude: 59.9075, longitude: 10.7531);

    // Set timezones: anchor has +02:00, close1 has +02:00, time61 has +02:00, utc1030 has UTC, nooff1200 has NULL.
    SetTimezone(library, anchor.Id, "+02:00");
    SetTimezone(library, closeNearTimeNearPos.Id, "+02:00");
    SetTimezone(library, closeAt61Min.Id, "+02:00");
    SetTimezone(library, closeUtcOffset.Id, "UTC");
    SetTimezone(library, closeNoOffset.Id, null);
    SetTimezone(library, closeAt600m.Id, "+02:00");
    SetTimezone(library, closeInferredPos.Id, "+02:00");

    // Seed copy_descriptors: anchor = unit vector e0; close items have cosine ~0.9 (distance ~0.1); far = e1 (distance 1.0).
    var e0 = UnitVector(1f, 0f);
    var nearVec = UnitVector(0.9f, (float)Math.Sqrt(1.0 - 0.81));
    var e1 = UnitVector(0f, 1f);

    WriteDescriptor(library, anchor.Id, e0);
    WriteDescriptor(library, closeNearTimeNearPos.Id, nearVec);
    WriteDescriptor(library, closeAt61Min.Id, nearVec);
    WriteDescriptor(library, closeUtcOffset.Id, nearVec);
    WriteDescriptor(library, closeNoOffset.Id, nearVec);
    WriteDescriptor(library, closeDateOnly.Id, nearVec);
    WriteDescriptor(library, closeMonthOnly.Id, nearVec);
    WriteDescriptor(library, closeAt600m.Id, nearVec);
    WriteDescriptor(library, closeInferredPos.Id, nearVec);
    WriteDescriptor(library, farPicture.Id, e1);
    WriteDescriptor(library, undated.Id, nearVec);
    WriteDescriptor(library, unplaced.Id, nearVec);
    WriteDescriptor(library, userTimeTarget.Id, nearVec);

    // Seed item_places rows: own_position = 1 for placed photos, own_position = 0 for closeInferredPos.
    WriteItemPlace(library, anchor.Id, 59.9075, 10.7531, ownPosition: 1, contextOnly: 0);
    WriteItemPlace(library, closeNearTimeNearPos.Id, 59.9102, 10.7531, ownPosition: 1, contextOnly: 0);
    WriteItemPlace(library, closeAt61Min.Id, 59.9075, 10.7531, ownPosition: 1, contextOnly: 0);
    WriteItemPlace(library, closeUtcOffset.Id, 59.9075, 10.7531, ownPosition: 1, contextOnly: 0);
    WriteItemPlace(library, closeNoOffset.Id, 59.9075, 10.7531, ownPosition: 1, contextOnly: 0);
    WriteItemPlace(library, closeDateOnly.Id, 59.9075, 10.7531, ownPosition: 1, contextOnly: 0);
    WriteItemPlace(library, closeMonthOnly.Id, 59.9075, 10.7531, ownPosition: 1, contextOnly: 0);
    WriteItemPlace(library, closeAt600m.Id, 59.9129, 10.7531, ownPosition: 1, contextOnly: 0);
    WriteItemPlace(library, closeInferredPos.Id, 59.9075, 10.7531, ownPosition: 0, contextOnly: 0);
    WriteItemPlace(library, farPicture.Id, 59.9075, 10.7531, ownPosition: 1, contextOnly: 0);
    WriteItemPlace(library, userTimeTarget.Id, 59.9075, 10.7531, ownPosition: 1, contextOnly: 0);

    // Seed OCR text on close1 only so we can verify distance + textInPhotos search intersection.
    using (var connection = library.Open())
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      TextInPhotoStore.Upsert(command, new TextInPhotoReading(
          closeNearTimeNearPos.Id,
          "beacon-unique-word",
          0,
          null,
          "test",
          "1",
          "en",
          1,
          library.RevisionOf(closeNearTimeNearPos.Id),
          "large",
          null,
          "2026-01-01T00:00:00.000Z"));
      transaction.Commit();
    }

    library.MarkAllChecked();

    using var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.SourceRoot);
    var http = sidecar.Http;

    // 1. Picture distance keeps rows with 1 - cosine <= 0.25 and excludes far (1.0) and noDescriptor.
    var picQuery = await PostJsonAsync(http, "/api/app/query", $$$"""{"distance":{"minnexItemId":"{{{anchor.Id}}}","picture":0.25}}""");
    var picMembers = MembersOf(picQuery);
    Require(picMembers.Contains(anchor.Ordinal) && picMembers.Contains(closeNearTimeNearPos.Ordinal), "Picture distance should keep anchor and close photos.");
    Require(!picMembers.Contains(farPicture.Ordinal) && !picMembers.Contains(noDescriptor.Ordinal), "Picture distance should exclude far photo and photo without descriptor.");
    var distHeader = picQuery["distance"]!;
    Require(distHeader["minnexItemId"]!.GetValue<string>() == anchor.Id
        && Math.Abs(distHeader["picture"]!.GetValue<double>() - 0.25) < 1e-9
        && distHeader["timeSeconds"] is null
        && distHeader["positionMetres"] is null
        && distHeader["matches"]!.GetValue<int>() == picMembers.Length,
        $"header.distance should reflect request and match count: {distHeader.ToJsonString()}.");

    // Verify CopyDescriptorIndex puts the photo itself first among equals (distance 0).
    var exactQuery = await PostJsonAsync(http, "/api/app/query", $$$"""{"distance":{"minnexItemId":"{{{anchor.Id}}}","picture":0.0}}""");
    Require(MembersOf(exactQuery).SequenceEqual(new[] { anchor.Ordinal }), "picture: 0 should keep only the selected photo itself.");

    // 2. timeSeconds: 3600 keeps within 1 hour, excludes 61 minutes; compares offset moments and clock times properly.
    var hourQuery = await PostJsonAsync(http, "/api/app/query", $$$"""{"distance":{"minnexItemId":"{{{anchor.Id}}}","picture":0.25,"timeSeconds":3600}}""");
    var hourMembers = MembersOf(hourQuery);
    Require(hourMembers.Contains(anchor.Ordinal) && hourMembers.Contains(closeNearTimeNearPos.Ordinal), "Within 3600s should keep 30m photo.");
    Require(!hourMembers.Contains(closeAt61Min.Ordinal), "Within 3600s must exclude 61m photo.");
    Require(hourMembers.Contains(closeUtcOffset.Ordinal), "12:00+02:00 and 10:30Z are 30m apart as moments and must be kept.");
    Require(hourMembers.Contains(closeDateOnly.Ordinal), "Date-only photo on 2024-06-15 has distance 0 from 2024-06-15T12:00:00.");
    Require(hourMembers.Contains(closeMonthOnly.Ordinal), "Month-only photo in 2024-06 has distance 0 from 2024-06-15T12:00:00.");
    Require(!hourMembers.Contains(undated.Ordinal), "Undated photo must be excluded when timeSeconds is set.");
    Require(!hourMembers.Contains(userTimeTarget.Id == "" ? -1 : userTimeTarget.Ordinal), "Photo from 2020 must be excluded before setCaptureTime.");

    // Exact 30m offset moment check: 12:00+02:00 vs 10:30Z -> kept at 1800s, excluded at 1799s.
    var thirtyMin = await PostJsonAsync(http, "/api/app/query", $$$"""{"distance":{"minnexItemId":"{{{anchor.Id}}}","picture":0.25,"timeSeconds":1800}}""");
    var underThirtyMin = await PostJsonAsync(http, "/api/app/query", $$$"""{"distance":{"minnexItemId":"{{{anchor.Id}}}","picture":0.25,"timeSeconds":1799}}""");
    Require(MembersOf(thirtyMin).Contains(closeUtcOffset.Ordinal), "12:00+02:00 vs 10:30Z is 1800s and must be kept at 1800s.");
    Require(!MembersOf(underThirtyMin).Contains(closeUtcOffset.Ordinal), "12:00+02:00 vs 10:30Z is 1800s and must be excluded at 1799s.");

    // Clock time without offset vs offset: 12:00 (no offset) vs 12:30+02:00 -> 30m apart, NOT 2h30m.
    var noOffsetThirty = await PostJsonAsync(http, "/api/app/query", $$$"""{"distance":{"minnexItemId":"{{{closeNoOffset.Id}}}","picture":0.25,"timeSeconds":1800}}""");
    var noOffsetUnder = await PostJsonAsync(http, "/api/app/query", $$$"""{"distance":{"minnexItemId":"{{{closeNoOffset.Id}}}","picture":0.25,"timeSeconds":1799}}""");
    Require(MembersOf(noOffsetThirty).Contains(closeNearTimeNearPos.Ordinal), "12:00 (no offset) vs 12:30+02:00 is 30m in clock time and must be kept at 1800s.");
    Require(!MembersOf(noOffsetUnder).Contains(closeNearTimeNearPos.Ordinal), "12:00 (no offset) vs 12:30+02:00 is 30m in clock time and must be excluded at 1799s.");

    // Date-only and month-only cover their whole period (distance 0 even at timeSeconds: 0).
    var zeroSeconds = await PostJsonAsync(http, "/api/app/query", $$$"""{"distance":{"minnexItemId":"{{{anchor.Id}}}","picture":0.25,"timeSeconds":0}}""");
    var zeroMembers = MembersOf(zeroSeconds);
    Require(zeroMembers.Contains(closeDateOnly.Ordinal) && zeroMembers.Contains(closeMonthOnly.Ordinal), "Date-only and month-only photos must match at timeSeconds: 0.");

    // User time via setCaptureTime replaces the minnex item's stored value.
    var setTime = await PostJsonAsync(http, "/api/app/intent/setCaptureTime", $$$"""{"targets":["{{{userTimeTarget.Id}}}"],"payload":{"at":"2024-06-15T12:15:00"},"surface":"photo_view"}""");
    Require(setTime["applied"] is not null || setTime["changeSetId"] is not null, $"setCaptureTime should apply: {setTime.ToJsonString()}.");
    await WaitForMemberAsync(http, $$$"""{"distance":{"minnexItemId":"{{{anchor.Id}}}","picture":0.25,"timeSeconds":3600}}""", userTimeTarget.Ordinal, present: true);

    // 3. positionMetres: 500 keeps 300 m, excludes 600 m, and NEVER keeps inferred-only place.
    var posQuery = await PostJsonAsync(http, "/api/app/query", $$$"""{"distance":{"minnexItemId":"{{{anchor.Id}}}","picture":0.25,"positionMetres":500}}""");
    var posMembers = MembersOf(posQuery);
    Require(posMembers.Contains(anchor.Ordinal) && posMembers.Contains(closeNearTimeNearPos.Ordinal), "positionMetres 500 should keep anchor and 300m photo.");
    Require(!posMembers.Contains(closeAt600m.Ordinal), "positionMetres 500 must exclude 600m photo.");
    Require(!posMembers.Contains(closeInferredPos.Ordinal), "positionMetres must never keep a photo with only an inferred place (own_position = 0).");
    Require(!posMembers.Contains(unplaced.Ordinal), "positionMetres must exclude unplaced photos.");

    // 4. Intersections: two distances + selections + scope + search, and header.distance.matches is distance-set intersection size.
    var intersected = await PostJsonAsync(http, "/api/app/query", $$$"""
        {
          "distance": { "minnexItemId": "{{{anchor.Id}}}", "picture": 0.25, "timeSeconds": 3600, "positionMetres": 500 },
          "selections": { "date": { "selected": ["date:2024"] } },
          "scope": { "minnexItemIds": ["{{{anchor.Id}}}", "{{{closeNearTimeNearPos.Id}}}", "{{{farPicture.Id}}}"] }
        }
        """);
    Require(MembersOf(intersected).Order().SequenceEqual(new[] { anchor.Ordinal, closeNearTimeNearPos.Ordinal }.Order()),
        "Distance should intersect with selections and scope.");
    Require(intersected["distance"]!["matches"]!.GetValue<int>() >= 2 && intersected["distance"]!["matches"]!.GetValue<int>() > 2,
        $"header.distance.matches should report the intersection size of the distance sets (before scope narrowing); got {intersected["distance"]!.ToJsonString()}.");

    var withSearch = await PostJsonAsync(http, "/api/app/query", $$$"""
        {
          "distance": { "minnexItemId": "{{{anchor.Id}}}", "picture": 0.25, "timeSeconds": 3600, "positionMetres": 500 },
          "search": { "kind": "textInPhotos", "value": "beacon-unique-word" }
        }
        """);
    Require(MembersOf(withSearch).SequenceEqual(new[] { closeNearTimeNearPos.Ordinal }), "Distance should intersect with search.");

    // 5. 409 distance_not_available for missing descriptor, missing capture time, missing position, and inferred-only position.
    await RequireErrorAsync(http, $$$"""{"distance":{"minnexItemId":"{{{noDescriptor.Id}}}","picture":0.5}}""", HttpStatusCode.Conflict, "distance_not_available", null, CopyDescriptorIndex.MissingDescriptorReason);
    await RequireErrorAsync(http, $$$"""{"distance":{"minnexItemId":"{{{undated.Id}}}","picture":0.5,"timeSeconds":3600}}""", HttpStatusCode.Conflict, "distance_not_available", null, LibraryDistanceEvaluator.MissingCaptureTimeReason);
    await RequireErrorAsync(http, $$$"""{"distance":{"minnexItemId":"{{{unplaced.Id}}}","picture":0.5,"positionMetres":500}}""", HttpStatusCode.Conflict, "distance_not_available", null, LibraryDistanceEvaluator.MissingPositionReason);
    await RequireErrorAsync(http, $$$"""{"distance":{"minnexItemId":"{{{closeInferredPos.Id}}}","picture":0.5,"positionMetres":500}}""", HttpStatusCode.Conflict, "distance_not_available", null, LibraryDistanceEvaluator.MissingPositionReason);

    // 6. Full validation error table (400 VALIDATION_ERROR).
    await RequireErrorAsync(http, """{"distance":"bad"}""", HttpStatusCode.BadRequest, "VALIDATION_ERROR", "distance", "distance must be { minnexItemId, picture, timeSeconds, positionMetres }.");
    await RequireErrorAsync(http, """{"distance":{"picture":0.5}}""", HttpStatusCode.BadRequest, "VALIDATION_ERROR", "distance.minnexItemId", "The distance filter needs the minnex item id of the selected photo.");
    await RequireErrorAsync(http, """{"distance":{"minnexItemId":"   ","picture":0.5}}""", HttpStatusCode.BadRequest, "VALIDATION_ERROR", "distance.minnexItemId", "The distance filter needs the minnex item id of the selected photo.");
    await RequireErrorAsync(http, $$$"""{"distance":{"minnexItemId":"{{{anchor.Id}}}"}}""", HttpStatusCode.BadRequest, "VALIDATION_ERROR", "distance.picture", "picture is a distance from 0 to 2.");
    await RequireErrorAsync(http, $$$"""{"distance":{"minnexItemId":"{{{anchor.Id}}}","picture":null}}""", HttpStatusCode.BadRequest, "VALIDATION_ERROR", "distance.picture", "picture is a distance from 0 to 2.");
    await RequireErrorAsync(http, $$$"""{"distance":{"minnexItemId":"{{{anchor.Id}}}","picture":-0.01}}""", HttpStatusCode.BadRequest, "VALIDATION_ERROR", "distance.picture", "picture is a distance from 0 to 2.");
    await RequireErrorAsync(http, $$$"""{"distance":{"minnexItemId":"{{{anchor.Id}}}","picture":2.01}}""", HttpStatusCode.BadRequest, "VALIDATION_ERROR", "distance.picture", "picture is a distance from 0 to 2.");
    await RequireErrorAsync(http, $$$"""{"distance":{"minnexItemId":"{{{anchor.Id}}}","picture":0.5,"timeSeconds":-1}}""", HttpStatusCode.BadRequest, "VALIDATION_ERROR", "distance.timeSeconds", "timeSeconds is a whole number of seconds, 0 or more.");
    await RequireErrorAsync(http, $$$"""{"distance":{"minnexItemId":"{{{anchor.Id}}}","picture":0.5,"timeSeconds":1.5}}""", HttpStatusCode.BadRequest, "VALIDATION_ERROR", "distance.timeSeconds", "timeSeconds is a whole number of seconds, 0 or more.");
    await RequireErrorAsync(http, $$$"""{"distance":{"minnexItemId":"{{{anchor.Id}}}","picture":0.5,"positionMetres":-1}}""", HttpStatusCode.BadRequest, "VALIDATION_ERROR", "distance.positionMetres", "positionMetres is a number of metres, 0 or more.");
    await RequireErrorAsync(http, """{"distance":{"minnexItemId":"minnex_item_missing","picture":0.5}}""", HttpStatusCode.BadRequest, "VALIDATION_ERROR", "distance.minnexItemId", "Minnex item 'minnex_item_missing' was not found.");
  }

  private static async Task WaitForMemberAsync(HttpClient http, string body, int ordinal, bool present)
  {
    var deadline = DateTime.UtcNow.AddSeconds(15);
    while (DateTime.UtcNow < deadline)
    {
      var response = await PostJsonAsync(http, "/api/app/query", body);
      if (MembersOf(response).Contains(ordinal) == present)
      {
        return;
      }

      await Task.Delay(100);
    }

    throw new InvalidOperationException($"Timed out waiting for ordinal {ordinal} present={present}.");
  }

  private static async Task RequireErrorAsync(HttpClient http, string body, HttpStatusCode status, string code, string? field, string message)
  {
    using var response = await http.PostAsync("/api/app/query", new StringContent(body, Encoding.UTF8, "application/json"));
    var text = await response.Content.ReadAsStringAsync();
    Require(response.StatusCode == status, $"Expected {(int)status} for {body}, got {(int)response.StatusCode}: {text}");
    var error = JsonNode.Parse(text)!["error"]!;
    Require(error["code"]!.GetValue<string>() == code, $"Expected error code '{code}', got '{error["code"]}': {text}");
    Require(error["message"]!.GetValue<string>() == message, $"Expected error message '{message}', got '{error["message"]}': {text}");
    if (field is not null)
    {
      Require(error["details"]!["field"]!.GetValue<string>() == field, $"Expected error field '{field}', got '{error["details"]?["field"]}': {text}");
    }
  }

  private static async Task<JsonNode> PostJsonAsync(HttpClient http, string path, string body)
  {
    using var response = await http.PostAsync(path, new StringContent(body, Encoding.UTF8, "application/json"));
    var text = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"POST {path} failed ({(int)response.StatusCode}): {text}");
    return JsonNode.Parse(text)!;
  }

  private static int[] MembersOf(JsonNode response) =>
      response["columns"]!["members"]!.AsArray().Select(node => node!.GetValue<int>()).ToArray();

  private static void SetTimezone(LibraryViewTestLibrary library, string minnexItemId, string? timezone) =>
      library.Execute("UPDATE minnex_items SET captured_at_timezone = $tz WHERE id = $id;", ("$tz", timezone), ("$id", minnexItemId));

  private static void WriteDescriptor(LibraryViewTestLibrary library, string minnexItemId, float[] vector)
  {
    var quantized = ImageEmbeddingMath.Quantize(vector);
    var bytes = quantized.Select(value => unchecked((byte)value)).ToArray();
    library.Execute(
        """
        INSERT INTO copy_descriptors (minnex_item_id, state, model_id, dimension, descriptor, source_revision_id, source_tier, stage_version, read_at)
        VALUES ($id, 'read', $model, $dim, $blob, $rev, 'medium', 1, '2026-01-01T00:00:00.000Z');
        """,
        ("$id", minnexItemId),
        ("$model", ModelCatalog.CopyNceId),
        ("$dim", bytes.Length),
        ("$blob", bytes),
        ("$rev", library.RevisionOf(minnexItemId)));
  }

  private static void WriteItemPlace(LibraryViewTestLibrary library, string minnexItemId, double latitude, double longitude, int ownPosition, int contextOnly) =>
      library.Execute(
          """
          INSERT INTO item_places (minnex_item_id, latitude, longitude, place_source, own_position, context_only, inputs, stage_version, derived_by, derived_at)
          VALUES ($id, $lat, $lon, $source, $own, $ctx, 'test', 1, 'name_places', '2026-01-01T00:00:00.000Z');
          """,
          ("$id", minnexItemId),
          ("$lat", latitude),
          ("$lon", longitude),
          ("$source", ownPosition == 1 ? "gps" : "nearby"),
          ("$own", ownPosition),
          ("$ctx", contextOnly));

  private static float[] UnitVector(float c0, float c1)
  {
    var vector = new float[CopyDescriptorEncoder.Dimensions];
    vector[0] = c0;
    vector[1] = c1;
    ImageEmbeddingMath.NormalizeInPlace(vector);
    return vector;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
