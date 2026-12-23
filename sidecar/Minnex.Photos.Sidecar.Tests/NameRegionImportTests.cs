using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

/// <summary>
/// An import without models of three corpus photos (one plain, one with an XMP Face region for Carl,
/// one with an XMP Pet region for Rex): Carl becomes a person, Rex becomes a pet, both are marked
/// unmatched in <c>item_people</c>, exposed via <c>GET /api/app/minnex-items/{id}/faces</c>,
/// <c>POST /api/app/query</c> (<c>scope.nameRegionsWithoutFace</c>), and the Library Details filter,
/// and undoing the import removes all of their rows.
/// </summary>
internal static class NameRegionImportTests
{
  public static async Task RunAsync(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "standard");
    await GoalFolder.UseAsync("name-regions", root => XmpPersonAndPetRegionsAreCountedAndClearedOnUndoAsync(repoRoot, root));
  }

  private static async Task<bool> XmpPersonAndPetRegionsAreCountedAndClearedOnUndoAsync(string repoRoot, string root)
  {
    var folder = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), "Pictures"), repoRoot);
    var plain = folder.Photo("plain", "standard/photos/coco_2017/val2017/000000350148.jpg", "plain.jpg");
    var carl = folder.Photo("carl", "standard/photos/coco_2017/val2017/000000540502.jpg", "carl.jpg");
    var rex = folder.Photo("rex", "standard/photos/fusion_sets/folders_own_or_date/Rome trip/IMG_4001.JPG", "rex.jpg");

    File.WriteAllText(carl.Path + ".xmp", RegionSidecar("Carl", "Face", 0.1, 0.1, 0.1, 0.1));
    File.WriteAllText(rex.Path + ".xmp", RegionSidecar("Rex", "Pet", 0.5, 0.5, 0.2, 0.2));

    await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
    var job = await engine.ImportAsync(folder.Path);
    await engine.WatchAsync(job, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
    var snapshot = engine.Snapshot(job);

    var plainId = snapshot.PhotoOf(plain) ?? throw new InvalidOperationException("Plain photo missing.");
    var carlId = snapshot.PhotoOf(carl) ?? throw new InvalidOperationException("Carl photo missing.");
    var rexId = snapshot.PhotoOf(rex) ?? throw new InvalidOperationException("Rex photo missing.");

    // Wait for background people learning and library feed to surface both unmatched regions.
    await WaitUntilAsync(
        async () =>
        {
          var scopeCounts = await PostAsync(engine, "/api/app/library/counts", new { query = new { scope = new { nameRegionsWithoutFace = true } } });
          var detailCounts = await PostAsync(engine, "/api/app/library/counts", new { query = new { selections = new { detail = new { selected = new[] { "detail:name_region_without_face" } } } } });
          return scopeCounts["itemCount"]?.GetValue<int>() == 2 && detailCounts["itemCount"]?.GetValue<int>() == 2;
        },
        () =>
        {
          var fpn = engine.Text("SELECT COALESCE(group_concat(name || ':' || source, '|'), '') FROM file_person_names;");
          var pers = engine.Text("SELECT COALESCE(group_concat(name || ':' || COALESCE(kind, 'person'), '|'), '') FROM persons;");
          var ip = engine.Text("SELECT COALESCE(group_concat(minnex_item_id || ':' || person_id || ':' || faced || ':' || unmatched_region, '|'), '') FROM item_people;");
          var subtasks = engine.Text("SELECT COALESCE(group_concat(stage_id || '=' || state, ', '), '') FROM job_subtasks;");
          return $"Both Carl and Rex appear in scope.nameRegionsWithoutFace and the Details filter. fpn=[{fpn}] persons=[{pers}] item_people=[{ip}] subtasks=[{subtasks}]";
        });

    var scopedIds = await QueryItemIdsAsync(engine, new { scope = new { nameRegionsWithoutFace = true } });
    var expected = new[] { carlId, rexId }.Order(StringComparer.Ordinal).ToArray();
    Require(scopedIds.Order(StringComparer.Ordinal).SequenceEqual(expected),
        $"scope.nameRegionsWithoutFace holds Carl and Rex only: {string.Join(", ", scopedIds)}");

    var filteredIds = await QueryItemIdsAsync(engine, new { selections = new { detail = new { selected = new[] { "detail:name_region_without_face" } } } });
    Require(filteredIds.Order(StringComparer.Ordinal).SequenceEqual(expected),
        $"Details filter detail:name_region_without_face holds Carl and Rex only: {string.Join(", ", filteredIds)}");

    // Negative: non-boolean scope.nameRegionsWithoutFace is rejected with HTTP 400 and field name.
    using (var badResponse = await engine.Http.PostAsJsonAsync("/api/app/query", new { scope = new { nameRegionsWithoutFace = "yes" } }))
    {
      var badBody = await badResponse.Content.ReadAsStringAsync();
      Require(badResponse.StatusCode == HttpStatusCode.BadRequest, $"Invalid nameRegionsWithoutFace returns 400, got {(int)badResponse.StatusCode}: {badBody}");
      var badJson = JsonNode.Parse(badBody)!;
      Require(badJson["error"]?["details"]?["field"]?.GetValue<string>() == "scope.nameRegionsWithoutFace",
          $"Validation error identifies scope.nameRegionsWithoutFace: {badBody}");
    }

    var carlPersonId = engine.Text("SELECT id FROM persons WHERE name = 'Carl' AND kind IS NULL AND created_by = 'embedded_name' AND state = 'active';");
    var rexPetId = engine.Text("SELECT id FROM persons WHERE name = 'Rex' AND kind = 'pet' AND created_by = 'embedded_name' AND state = 'active';");
    Require(carlPersonId is not null, "Carl is created as an active person from the files.");
    Require(rexPetId is not null, "Rex is created as an active pet from the files.");

    Require(engine.Scalar("SELECT COUNT(*) FROM item_people WHERE minnex_item_id = $item AND person_id = $person AND faced = 1 AND unmatched_region = 1;",
        ("$item", carlId), ("$person", carlPersonId!)) == 1, "Carl has faced = 1, unmatched_region = 1 on his photo.");
    Require(engine.Scalar("SELECT COUNT(*) FROM item_people WHERE minnex_item_id = $item AND person_id = $pet AND faced = 0 AND unmatched_region = 1;",
        ("$item", rexId), ("$pet", rexPetId!)) == 1, "Rex has faced = 0, unmatched_region = 1 on his photo.");
    Require(engine.Scalar("SELECT COUNT(*) FROM pet_photo_members WHERE minnex_item_id = $item AND pet_id = $pet;",
        ("$item", rexId), ("$pet", rexPetId!)) == 1, "Rex's photo is listed with the pet.");
    Require(engine.Scalar("SELECT COUNT(*) FROM item_people WHERE minnex_item_id = $item;", ("$item", plainId)) == 0,
        "The plain photo has no item_people row.");

    var carlFaces = await GetAsync(engine, $"/api/app/minnex-items/{Uri.EscapeDataString(carlId)}/faces");
    var carlEntry = carlFaces["people"]!.AsArray().Single()!.AsObject();
    Require(carlEntry["personId"]!.GetValue<string>() == carlPersonId && carlEntry["unmatchedRegion"]!.GetValue<bool>(),
        $"Carl's faces endpoint reports unmatchedRegion true: {carlEntry.ToJsonString()}");

    var rexFaces = await GetAsync(engine, $"/api/app/minnex-items/{Uri.EscapeDataString(rexId)}/faces");
    var rexEntry = rexFaces["people"]!.AsArray().Single()!.AsObject();
    Require(rexEntry["personId"]!.GetValue<string>() == rexPetId && rexEntry["unmatchedRegion"]!.GetValue<bool>(),
        $"Rex's faces endpoint reports unmatchedRegion true: {rexEntry.ToJsonString()}");

    var plainFaces = await GetAsync(engine, $"/api/app/minnex-items/{Uri.EscapeDataString(plainId)}/faces");
    Require(plainFaces["people"]!.AsArray().Count == 0, "The plain photo lists no people.");

    // Undoing the import clears all item_people and pet_photo_members rows for its photos.
    await PostAsync(engine, $"/api/app/imports/{Uri.EscapeDataString(job)}/undo", new { });
    Require(engine.Scalar("SELECT COUNT(*) FROM item_people WHERE minnex_item_id IN ($a, $b, $c);",
        ("$a", plainId), ("$b", carlId), ("$c", rexId)) == 0,
        "Undoing the import leaves zero item_people rows for its photos.");
    Require(engine.Scalar("SELECT COUNT(*) FROM pet_photo_members WHERE minnex_item_id IN ($a, $b, $c);",
        ("$a", plainId), ("$b", carlId), ("$c", rexId)) == 0,
        "Undoing the import leaves zero pet_photo_members rows for its photos.");
    var afterUndoCounts = await PostAsync(engine, "/api/app/library/counts", new { query = new { scope = new { nameRegionsWithoutFace = true } } });
    Require(afterUndoCounts["itemCount"]!.GetValue<int>() == 0, $"After undo, unmatched regions scope counts 0: {afterUndoCounts.ToJsonString()}");

    Console.WriteLine("  XMP person and pet regions without models: counted, queried, filtered, and cleared on import undo.");
    return true;
  }

  private static string RegionSidecar(string name, string type, double x, double y, double w, double h) =>
      string.Create(System.Globalization.CultureInfo.InvariantCulture,
          $"""
          <?xml version="1.0" encoding="UTF-8"?>
          <x:xmpmeta xmlns:x="adobe:ns:meta/">
           <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
            <rdf:Description rdf:about=""
              xmlns:mwg-rs="http://www.metadataworkinggroup.com/schemas/regions/"
              xmlns:stArea="http://ns.adobe.com/xmp/sType/Area#"
              xmlns:stDim="http://ns.adobe.com/xap/1.0/sType/Dimensions#">
             <mwg-rs:Regions rdf:parseType="Resource">
              <mwg-rs:AppliedToDimensions stDim:w="640" stDim:h="480" stDim:unit="pixel"/>
              <mwg-rs:RegionList>
               <rdf:Bag>
                <rdf:li rdf:parseType="Resource">
                 <mwg-rs:Name>{name}</mwg-rs:Name>
                 <mwg-rs:Type>{type}</mwg-rs:Type>
                 <mwg-rs:Area stArea:x="{x}" stArea:y="{y}" stArea:w="{w}" stArea:h="{h}" stArea:unit="normalized"/>
                </rdf:li>
               </rdf:Bag>
              </mwg-rs:RegionList>
             </mwg-rs:Regions>
            </rdf:Description>
           </rdf:RDF>
          </x:xmpmeta>
          """);

  private static async Task<string[]> QueryItemIdsAsync(EngineImportLibrary engine, object queryBody)
  {
    var answer = await PostAsync(engine, "/api/app/query", queryBody);
    var ordinals = answer["columns"]!["members"]!.AsArray().Select(node => node!.GetValue<int>()).ToArray();
    if (ordinals.Length == 0)
    {
      return Array.Empty<string>();
    }

    var ids = await PostAsync(engine, "/api/app/library/tiles", new { ordinals, idsOnly = true });
    return ids["minnexItemIds"]!.AsArray().Select(node => node!.GetValue<string>()).ToArray();
  }

  private static async Task WaitUntilAsync(Func<Task<bool>> ready, Func<string> describe)
  {
    var deadline = DateTime.UtcNow.AddSeconds(15);
    while (DateTime.UtcNow < deadline)
    {
      if (await ready())
      {
        return;
      }

      await Task.Delay(250);
    }

    throw new InvalidOperationException($"Timed out waiting: {describe()}");
  }

  private static async Task<JsonNode> PostAsync(EngineImportLibrary engine, string path, object body)
  {
    using var response = await engine.Http.PostAsJsonAsync(path, body);
    var text = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"{path} answers: {(int)response.StatusCode} {text}");
    return JsonNode.Parse(text)!;
  }

  private static async Task<JsonNode> GetAsync(EngineImportLibrary engine, string path)
  {
    using var response = await engine.Http.GetAsync(path);
    var text = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"{path} answers: {(int)response.StatusCode} {text}");
    return JsonNode.Parse(text)!;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
