using Minnex.Photos.Sidecar;

/// <summary>
/// A photo the user marks as a collage: one person can be named on many of its faces, the names already in it are
/// offered first for its other faces, and the mark can be undone.
/// </summary>
internal static class CollageTests
{
  public static void Run()
  {
    ACollageOffersTheNamesAlreadyInIt();
    CollageScoringSuggestsGridsCountsRepeatsAndUsesPkOnlyQuery();
    Console.WriteLine("Collage tests passed.");
  }

  private static void ACollageOffersTheNamesAlreadyInIt()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(21);
    var anna = library.Person("Anna Berg");
    var items = new List<string>();
    var references = new List<string>();
    for (var index = 0; index < 4; index++)
    {
      var item = library.AddItem($"anna{index}", $"2019-0{index + 1}-15T09:00:00");
      items.Add(item);
      references.Add(library.AddFace(item, faces.Face("anna")));
    }

    var collage = library.AddItem("collage", "2020-05-01T12:00:00");
    items.Add(collage);
    var tiles = new[] { 0.15, 0.4, 0.65, 0.9 }.Select(x => library.AddFace(collage, faces.Face("anna"), x: x, w: 0.1, h: 0.12)).ToArray();
    library.Run("faces.assign", new { personId = anna }, references.ToArray());
    library.Sweep(items.ToArray());

    Require(library.Queries.FacesOfItem(collage)!["collage"]!.GetValue<bool>() == false, "A photo is not a collage until the user says so.");
    library.Run("faces.assign", new { personId = anna, twins = false }, new[] { tiles[0] }, surface: "photo_faces");
    var plain = library.Queries.Candidates(new[] { tiles[1] }, null, null, photoFace: true)["candidates"]!.AsArray();
    Require(plain.All(candidate => candidate!["personId"]!.GetValue<string>() != anna), "In a plain photo someone named on one face is not offered for another.");

    var mark = library.Run("markCollage", targets: new[] { collage }, surface: "photo_faces");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_collage_intent WHERE minnex_item_id = $id;", ("$id", collage)) == 1, "The mark is kept as the user's intent.");
    Require(library.Queries.FacesOfItem(collage)!["collage"]!.GetValue<bool>(), "The faces of the photo say it is a collage.");
    var offered = library.Queries.Candidates(new[] { tiles[1], tiles[2] }, null, null, photoFace: false)["candidates"]!.AsArray();
    var first = offered.First()!;
    Require(first["personId"]!.GetValue<string>() == anna, "In a collage the person already named in it is offered first, also for several faces at once.");
    var reason = first["reasons"]!.AsArray().First()!;
    Require(reason["kind"]!.GetValue<string>() == "in_collage" && reason["itemCount"]!.GetValue<int>() == 1, "The reason says how many times they are already in it.");

    library.Run("faces.assign", new { personId = anna, twins = false }, new[] { tiles[1], tiles[2] }, surface: "photo_faces");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM face_answers WHERE person_id = $id AND face_id IN (SELECT value FROM json_each($ids));", ("$id", anna), ("$ids", System.Text.Json.JsonSerializer.Serialize(tiles))) == 3,
            "One person can be named on several faces of a collage.");

    library.Run("undo", new { changeSetId = mark.ChangeSetId }, surface: "photo_faces");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_collage_intent;") == 0 && library.Queries.FacesOfItem(collage)!["collage"]!.GetValue<bool>() == false, "Undo takes the mark away.");

    Require(MaybeCollages(library).Contains(collage), "A photo with one person on several faces is offered as maybe a collage.");
    library.Run("markNotCollage", targets: new[] { collage }, surface: "people_page");
    Require(!MaybeCollages(library).Contains(collage), "A photo the user said is not a collage is not offered again.");
    library.Run("markCollage", targets: new[] { collage }, surface: "people_page");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_collage_rejections;") == 0 && library.Queries.FacesOfItem(collage)!["collage"]!.GetValue<bool>(),
            "Marking it a collage after all takes the no away.");
    library.Run("markNotCollage", targets: new[] { collage }, surface: "people_page");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_collage_intent;") == 0, "Not a collage takes a collage mark away.");
  }

  private static void CollageScoringSuggestsGridsCountsRepeatsAndUsesPkOnlyQuery()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(29);
    var anna = library.Person("Anna Berg");
    var items = new List<string>();
    var annaFaces = new List<string>();

    // Seed Anna with 4 reference photos so learning owns her faces cleanly.
    for (var i = 0; i < 4; i++)
    {
      var item = library.AddItem($"ref_{i}", $"2020-0{i + 1}-10T10:00:00");
      items.Add(item);
      annaFaces.Add(library.AddFace(item, faces.Face("anna")));
    }

    // 1. 2x2 selfie grid with Anna on 4 faces (dy = 0.58 >= 0.28, maxSameIdentity = 4 >= 3) -> suggested = true, twiceCount = 4.
    var grid = library.AddItem("grid4", "2021-02-01T12:00:00");
    items.Add(grid);
    var gridFaces = new[]
    {
      library.AddFace(grid, faces.Face("anna"), x: 0.25, y: 0.20, w: 0.12, h: 0.14),
      library.AddFace(grid, faces.Face("anna"), x: 0.75, y: 0.20, w: 0.12, h: 0.14),
      library.AddFace(grid, faces.Face("anna"), x: 0.25, y: 0.78, w: 0.12, h: 0.14),
      library.AddFace(grid, faces.Face("anna"), x: 0.75, y: 0.78, w: 0.12, h: 0.14),
    };
    InsertCameraProfile(library, grid);

    // 2. Vertical 2-panel split from camera (Anna on 2 faces, dy = 0.58 >= 0.28) -> suggested = true, notCamera = false.
    var verticalSplit = library.AddItem("vsplit2", "2021-03-01T12:00:00");
    items.Add(verticalSplit);
    var vsplitFaces = new[]
    {
      library.AddFace(verticalSplit, faces.Face("anna"), x: 0.50, y: 0.20, w: 0.12, h: 0.14),
      library.AddFace(verticalSplit, faces.Face("anna"), x: 0.50, y: 0.78, w: 0.12, h: 0.14),
    };
    InsertCameraProfile(library, verticalSplit);

    // 3. Normal camera group photo (Anna matched on 2 faces on same horizontal band, dy = 0.05 < 0.28) -> suggested = false, notCamera = false.
    var cameraGroup = library.AddItem("camgroup", "2021-04-01T12:00:00");
    items.Add(cameraGroup);
    var camGroupFaces = new[]
    {
      library.AddFace(cameraGroup, faces.Face("anna"), x: 0.30, y: 0.45, w: 0.12, h: 0.14),
      library.AddFace(cameraGroup, faces.Face("anna"), x: 0.65, y: 0.50, w: 0.12, h: 0.14),
    };
    InsertCameraProfile(library, cameraGroup);

    // 4. Non-camera 2-face match (no capture_profile -> notCamera = true) -> suggested = true.
    var nonCamera = library.AddItem("noncam2", "2021-05-01T12:00:00");
    items.Add(nonCamera);
    var nonCamFaces = new[]
    {
      library.AddFace(nonCamera, faces.Face("anna"), x: 0.30, y: 0.45, w: 0.12, h: 0.14),
      library.AddFace(nonCamera, faces.Face("anna"), x: 0.65, y: 0.50, w: 0.12, h: 0.14),
    };

    library.Run("faces.assign", new { personId = anna, twins = false }, [.. annaFaces, .. gridFaces, .. vsplitFaces, .. camGroupFaces, .. nonCamFaces], surface: "photo_faces");
    library.Sweep(items.ToArray());

    var answer = System.Text.Json.Nodes.JsonNode.Parse(library.Queries.Circles("untangle").Json)!;
    var photos = answer["maybeCollages"]!["photos"]!.AsArray();
    var byId = photos.ToDictionary(node => node!["minnexItemId"]!.GetValue<string>(), node => node!.AsObject(), StringComparer.Ordinal);

    Require(photos[0]!["minnexItemId"]!.GetValue<string>() == grid, "4-face same-person collage sorts first.");
    Require(byId[grid]["twicePersonId"]!.GetValue<string>() == anna && byId[grid]["twiceCount"]!.GetValue<int>() == 4, "4-face collage reports twiceCount = 4.");
    Require(byId[grid]["suggested"]!.GetValue<bool>() && !byId[grid]["notCamera"]!.GetValue<bool>(), "4-face camera collage is suggested.");

    Require(byId[verticalSplit]["twiceCount"]!.GetValue<int>() == 2 && byId[verticalSplit]["suggested"]!.GetValue<bool>() && !byId[verticalSplit]["notCamera"]!.GetValue<bool>(),
        "Vertical 2-panel split with dy >= 0.28 is suggested even when taken by a camera.");

    Require(byId[cameraGroup]["twiceCount"]!.GetValue<int>() == 2 && !byId[cameraGroup]["suggested"]!.GetValue<bool>() && !byId[cameraGroup]["notCamera"]!.GetValue<bool>(),
        "Horizontal camera group photo with 2 faces is NOT auto-suggested as a collage.");

    Require(byId[nonCamera]["twiceCount"]!.GetValue<int>() == 2 && byId[nonCamera]["suggested"]!.GetValue<bool>() && byId[nonCamera]["notCamera"]!.GetValue<bool>(),
        "Non-camera photo with a repeated person is auto-suggested.");

    // Verify EXPLAIN QUERY PLAN for NotCameraAmong uses PK-only SEARCH with zero table SCAN and zero TEMP B-TREE.
    using var connection = PipelineSqlite.OpenRead(library.Path);
    var notCameraSet = PeopleQueries.NotCameraAmong(connection, [grid, verticalSplit, cameraGroup, nonCamera]);
    Require(notCameraSet.SetEquals([nonCamera]), "NotCameraAmong identifies only items lacking camera origin.");

    using var explain = connection.CreateCommand();
    explain.CommandText = """
        EXPLAIN QUERY PLAN
        SELECT m.id FROM minnex_items AS m
        LEFT JOIN capture_profiles AS p ON p.revision_id = m.shown_revision_id
        WHERE m.id IN ($p0, $p1, $p2, $p3)
          AND (p.revision_id IS NULL OR p.origin_kind <> 'camera' OR p.source_kind = 'scan');
        """;
    explain.Parameters.AddWithValue("$p0", grid);
    explain.Parameters.AddWithValue("$p1", verticalSplit);
    explain.Parameters.AddWithValue("$p2", cameraGroup);
    explain.Parameters.AddWithValue("$p3", nonCamera);
    var details = new List<string>();
    using (var reader = explain.ExecuteReader())
    {
      while (reader.Read())
      {
        details.Add(reader.GetString(3));
      }
    }

    Require(details.Count > 0, "EXPLAIN QUERY PLAN returned rows.");
    Require(details.All(line => !line.Contains("SCAN ", StringComparison.OrdinalIgnoreCase)), $"NotCameraAmong must never full-scan: {string.Join(" | ", details)}");
    Require(details.All(line => !line.Contains("TEMP B-TREE", StringComparison.OrdinalIgnoreCase)), $"NotCameraAmong must not build a temp B-tree: {string.Join(" | ", details)}");
  }

  private static void InsertCameraProfile(FaceTestLibrary library, string minnexItemId)
  {
    var revision = library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", minnexItemId));
    library.Execute(
        """
        INSERT OR REPLACE INTO capture_profiles (
          revision_id, mapping_version, evidence_version, format, format_kind, width, height,
          origin_kind, camera_data, source_key, source_kind, doc, frame_signals, classified_at
        )
        VALUES (
          $rev, 1, 1, 'jpeg', 'photo', 4000, 3000,
          'camera', 1, 'camera', 'camera', jsonb('{}'), jsonb('{}'), '2026-09-29T10:00:00.000Z'
        );
        """,
        ("$rev", revision));
  }

  private static string[] MaybeCollages(FaceTestLibrary library)
  {
    var answer = System.Text.Json.Nodes.JsonNode.Parse(library.Queries.Circles("untangle").Json)!;
    Require(answer["recurringUnnamedTotal"] is not null && answer["recurringUnnamedTotal"]!.GetValue<int>() >= 0, "Circles response includes recurringUnnamedTotal.");
    return [.. answer["maybeCollages"]!["photos"]!.AsArray().Select(photo => photo!["minnexItemId"]!.GetValue<string>())];
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
