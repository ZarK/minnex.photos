using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;

/// <summary>
/// Unit tests for <see cref="PeopleQueries.NextReviewBatch"/>: utility ranking across named persons and multi-day
/// unnamed clusters, reference-coverage and prominence boosts, <c>maxFaces</c> clamping, <c>personId</c> scoping,
/// <c>skippedKeys</c> filtering, empty payload, and immediate re-scoring after assign, reject, and undo.
/// </summary>
internal static class PeopleReviewBatchTests
{
  public static void Run()
  {
    NamedUtilityRanksProminentAndLowReferencePeopleFirst();
    ImmediateFamilyOutranksPeripheralAcquaintanceWithSameConfidence();
    HighConfidenceBatchesAndRecurringClustersOutrankHighPhotoCountMeTailGuesses();
    CohesiveRecentFamilyCoOccurringUnnamedClusterOutranksOldOrNoisyCluster();
    GroupExpandedTilesReportRealSimilarityAndBoundsAndCancellationHold();
    AnimalReviewBatchMeasuresRealPetSimilarityAndRunnerUp();
    UnnamedRecurringClustersSurfaceWithCandidatesAndHonorSkipAndClamp();
    GroupIdScopedBatchReturnsViewportSizedClusterWithFollowingAndTogetherConflicts();
    LiveRescoringReflectsAssignRejectAndUndoImmediately();
    HttpReviewBatchEndpointServesConfidenceRankingAndRejectsInvalidInputsAsync().GetAwaiter().GetResult();
    Console.WriteLine("People review batch tests passed.");
  }

  private static void NamedUtilityRanksProminentAndLowReferencePeopleFirst()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(2601);
    faces.LookAlike("anna-sugg", "anna", 0.56);
    faces.LookAlike("ben-sugg", "ben", 0.56);

    var anna = library.Person("Anna Berg");
    var ben = library.Person("Ben Dahl");
    // Make Anna "me" and favourite so her prominence is clearly higher when batch sizes match.
    library.Run("people.setMe", new { }, [anna], surface: "person_page");
    library.Run("people.update", new { favourite = true }, [anna], surface: "person_page");

    var items = new List<string>();
    var annaRefs = new List<string>();
    var benRefs = new List<string>();
    for (var i = 0; i < 6; i++)
    {
      var ia = library.AddItem($"ra_{i}", $"2021-01-{(i + 1):D2}T10:00:00");
      items.Add(ia);
      annaRefs.Add(library.AddFace(ia, faces.Face("anna", 0.02)));
    }

    // Give Ben 32 references (>= 30, so no <30 coverage boost) and Anna 6 references (< 30 boost + prominence).
    for (var i = 0; i < 32; i++)
    {
      var ib = library.AddItem($"rb_{i}", $"2021-{(i % 12 + 1):D2}-{(i % 20 + 1):D2}T11:00:00");
      items.Add(ib);
      benRefs.Add(library.AddFace(ib, faces.Face("ben", 0.02)));
    }

    for (var i = 0; i < 6; i++)
    {
      var sa = library.AddItem($"sa_{i}", $"2022-03-{(i + 1):D2}T12:00:00");
      items.Add(sa);
      library.AddFace(sa, faces.Face("anna-sugg", 0.015));

      var sb = library.AddItem($"sb_{i}", $"2022-04-{(i + 1):D2}T12:00:00");
      items.Add(sb);
      library.AddFace(sb, faces.Face("ben-sugg", 0.015));
    }

    library.Run("faces.assign", new { personId = anna }, annaRefs.ToArray());
    library.Run("faces.assign", new { personId = ben }, benRefs.ToArray());
    library.Sweep(items.ToArray());

    var first = library.Queries.NextReviewBatch(maxFaces: 24)!;
    Require(first["kind"]!.GetValue<string>() == "named", $"Expected named batch, got {first["kind"]}.");
    Require(first["person"]!["id"]!.GetValue<string>() == anna, $"Expected Anna (me + favourite + <30 refs) ahead of Ben, got {first["person"]!["id"]}.");
    Require(first["batchKey"]!.GetValue<string>() == $"person:{anna}", "Batch key uses person:<id> format.");
    Require(first["remainingBatches"]!.GetValue<int>() >= 2, "Both Anna and Ben are counted in remainingBatches.");

    // Skipping Anna deals Ben next.
    var second = library.Queries.NextReviewBatch(maxFaces: 24, skippedKeys: [$"person:{anna}"])!;
    Require(second["kind"]!.GetValue<string>() == "named" && second["person"]!["id"]!.GetValue<string>() == ben,
        $"Skipping Anna should deal Ben next, got {second.ToJsonString()}.");

    // Unknown personId returns null (endpoint maps to 404).
    Require(library.Queries.NextReviewBatch(maxFaces: 24, personId: "person_does_not_exist") is null,
        "Unknown personId must return null rather than an empty success payload.");
  }

  private static void ImmediateFamilyOutranksPeripheralAcquaintanceWithSameConfidence()
  {
    using var library = new FaceTestLibrary();
    var uMe = OrthogonalBasisVector(0);
    var uChild = OrthogonalBasisVector(1);
    var uAcq = OrthogonalBasisVector(2);

    var me = library.Person("Parent One");
    var child = library.Person("Child One");
    var acq = library.Person("Old Acquaintance");
    library.Run("people.setMe", new { }, [me], surface: "person_page");
    library.Run("links.add", new { kind = "parent" }, [me, child], surface: "person_page");

    var items = new List<string>();
    var meRefs = new List<string>();
    var childRefs = new List<string>();
    var acqRefs = new List<string>();
    for (var i = 0; i < 6; i++)
    {
      var im = library.AddItem($"fam_me_{i}", $"2024-01-{(i + 1):D2}T10:00:00");
      items.Add(im);
      meRefs.Add(library.AddFace(im, QuantizedVector(uMe, seed: 9_000 + i, noise: 0.002)));

      var ic = library.AddItem($"fam_child_{i}", $"2024-02-{(i + 1):D2}T10:00:00");
      items.Add(ic);
      childRefs.Add(library.AddFace(ic, QuantizedVector(uChild, seed: 9_100 + i, noise: 0.002)));

      var ia = library.AddItem($"fam_acq_{i}", $"2024-03-{(i + 1):D2}T10:00:00");
      items.Add(ia);
      acqRefs.Add(library.AddFace(ia, QuantizedVector(uAcq, seed: 9_200 + i, noise: 0.002)));
    }

    // Identical batch size (6) and identical match confidence (~0.72) for both child and acquaintance.
    for (var i = 0; i < 6; i++)
    {
      var resC = DisjointSlotVector(startDim: 160 + (i * 8), length: 8);
      var childVec = CombineUnit((uChild, 0.72), (resC, Math.Sqrt(1.0 - (0.72 * 0.72))));
      var sc = library.AddItem($"fam_csugg_{i}", $"2024-04-{(i + 1):D2}T12:00:00");
      items.Add(sc);
      library.AddFace(sc, QuantizedVector(childVec, seed: 9_300 + i, noise: 0.0));

      var resA = DisjointSlotVector(startDim: 220 + (i * 8), length: 8);
      var acqVec = CombineUnit((uAcq, 0.72), (resA, Math.Sqrt(1.0 - (0.72 * 0.72))));
      var sa = library.AddItem($"fam_asugg_{i}", $"2024-05-{(i + 1):D2}T12:00:00");
      items.Add(sa);
      library.AddFace(sa, QuantizedVector(acqVec, seed: 9_400 + i, noise: 0.0));
    }

    library.Run("faces.assign", new { personId = me }, meRefs.ToArray());
    library.Run("faces.assign", new { personId = child }, childRefs.ToArray());
    library.Run("faces.assign", new { personId = acq }, acqRefs.ToArray());
    library.Sweep(items.ToArray());

    var first = library.Queries.NextReviewBatch(maxFaces: 24)!;
    Require(first["kind"]!.GetValue<string>() == "named" && first["person"]!["id"]!.GetValue<string>() == child,
        $"Expected immediate family member ({child}) ahead of acquaintance ({acq}) at equal confidence/count, got {first.ToJsonString()}.");

    var second = library.Queries.NextReviewBatch(maxFaces: 24, skippedKeys: [$"person:{child}"])!;
    Require(second["kind"]!.GetValue<string>() == "named" && second["person"]!["id"]!.GetValue<string>() == acq,
        $"Expected acquaintance ({acq}) after skipping family member, got {second.ToJsonString()}.");
  }

  private static void CohesiveRecentFamilyCoOccurringUnnamedClusterOutranksOldOrNoisyCluster()
  {
    using var library = new FaceTestLibrary();
    var uMe = OrthogonalBasisVector(0);
    var uRecent = OrthogonalBasisVector(1);
    var uOld = OrthogonalBasisVector(2);

    var me = library.Person("Me Person");
    library.Run("people.setMe", new { }, [me], surface: "person_page");
    var items = new List<string>();
    var meRefs = new List<string>();
    for (var i = 0; i < 4; i++)
    {
      var im = library.AddItem($"cu_me_{i}", $"2025-01-{(i + 1):D2}T10:00:00");
      items.Add(im);
      meRefs.Add(library.AddFace(im, QuantizedVector(uMe, seed: 10_000 + i, noise: 0.002)));
    }

    // Recent cohesive unnamed cluster (4 days in 2025) co-occurring with Me on 2 photos.
    var recentFaces = new List<string>();
    for (var i = 0; i < 4; i++)
    {
      var ir = library.AddItem($"cu_rec_{i}", $"2025-06-{(i + 1):D2}T14:00:00");
      items.Add(ir);
      recentFaces.Add(library.AddFace(ir, QuantizedVector(uRecent, seed: 10_100 + i, noise: 0.003), x: 0.3));
      if (i < 2)
      {
        meRefs.Add(library.AddFace(ir, QuantizedVector(uMe, seed: 10_150 + i, noise: 0.002), x: 0.7));
      }
    }

    // Old peripheral unnamed cluster (4 days in 2012, alone).
    var oldFaces = new List<string>();
    for (var i = 0; i < 4; i++)
    {
      var io = library.AddItem($"cu_old_{i}", $"2012-03-{(i + 1):D2}T14:00:00");
      items.Add(io);
      oldFaces.Add(library.AddFace(io, QuantizedVector(uOld, seed: 10_200 + i, noise: 0.003)));
    }

    library.Run("faces.assign", new { personId = me }, meRefs.ToArray());
    library.Sweep(items.ToArray());

    var first = library.Queries.NextReviewBatch(maxFaces: 24)!;
    Require(first["kind"]!.GetValue<string>() == "unnamed", $"Expected unnamed batch, got {first.ToJsonString()}.");
    var firstIds = first["tiles"]!.AsArray().Select(t => t!["faceId"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
    Require(recentFaces.Any(firstIds.Contains),
        $"Expected recent family-co-occurring cohesive unnamed cluster ahead of 2012 peripheral cluster, got {first.ToJsonString()}.");
    var firstKey = first["batchKey"]!.GetValue<string>();

    var second = library.Queries.NextReviewBatch(maxFaces: 24, skippedKeys: [firstKey])!;
    Require(second["kind"]!.GetValue<string>() == "unnamed", $"Expected old unnamed cluster second, got {second.ToJsonString()}.");
    var secondIds = second["tiles"]!.AsArray().Select(t => t!["faceId"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
    Require(oldFaces.Any(secondIds.Contains), $"Expected 2012 peripheral cluster second, got {second.ToJsonString()}.");
  }

  private static void UnnamedRecurringClustersSurfaceWithCandidatesAndHonorSkipAndClamp()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(2602);
    faces.LookAlike("anna-sugg", "anna", 0.56);
    var anna = library.Person("Anna Berg");
    var items = new List<string>();
    var annaRefs = new List<string>();
    for (var i = 0; i < 6; i++)
    {
      var ia = library.AddItem($"a_{i}", $"2020-01-{(i + 1):D2}T10:00:00");
      items.Add(ia);
      annaRefs.Add(library.AddFace(ia, faces.Face("anna", 0.02)));
    }

    // Add 8 suggested faces for Anna so maxFaces clamping to minimum (4) is observable.
    for (var i = 0; i < 8; i++)
    {
      var sa = library.AddItem($"s_{i}", $"2021-02-{(i + 1):D2}T10:00:00");
      items.Add(sa);
      library.AddFace(sa, faces.Face("anna-sugg", 0.015));
    }

    // Add a recurring unnamed person across 6 different days (accompanied by Anna on two of those days).
    for (var i = 0; i < 6; i++)
    {
      var uItem = library.AddItem($"u_{i}", $"2022-05-{(i + 2):D2}T15:00:00");
      items.Add(uItem);
      library.AddFace(uItem, faces.Face("stranger-recurring", 0.015), x: 0.3);
      if (i < 2)
      {
        annaRefs.Add(library.AddFace(uItem, faces.Face("anna", 0.02), x: 0.7));
      }
    }

    library.Run("faces.assign", new { personId = anna }, annaRefs.ToArray());
    library.Sweep(items.ToArray());

    // Clamping maxFaces below MinReviewBatchFaces (1 -> 4) returns at most 4 tiles.
    var clamped = library.Queries.NextReviewBatch(maxFaces: 1, personId: anna)!;
    Require(clamped["kind"]!.GetValue<string>() == "named" && clamped["tiles"]!.AsArray().Count == PeopleQueries.MinReviewBatchFaces,
        $"Expected maxFaces=1 to clamp to {PeopleQueries.MinReviewBatchFaces}, got {clamped["tiles"]!.AsArray().Count}.");

    // Skipping Anna surfaces the recurring unnamed cluster with group metadata and tiles.
    var unnamed = library.Queries.NextReviewBatch(maxFaces: 24, skippedKeys: [$"person:{anna}"])!;
    Require(unnamed["kind"]!.GetValue<string>() == "unnamed", $"Expected unnamed recurring cluster, got {unnamed["kind"]}.");
    var groupKey = unnamed["batchKey"]!.GetValue<string>();
    Require(groupKey.StartsWith("group:", StringComparison.Ordinal), "Unnamed batch key starts with group:.");
    Require(unnamed["group"]!["dayCount"]!.GetValue<int>() >= 2 && unnamed["tiles"]!.AsArray().Count >= 4,
        $"Expected recurring multi-day cluster with tiles, got {unnamed["group"]!.ToJsonString()}.");
    Require(unnamed["group"]!["oftenWith"]!.AsArray().Any(entry => entry!["personId"]!.GetValue<string>() == anna),
        "Unnamed cluster includes Anna in oftenWith.");

    // Skipping both Anna and the unnamed cluster returns kind: "empty" with remainingBatches = 0.
    var empty = library.Queries.NextReviewBatch(maxFaces: 24, skippedKeys: [$"person:{anna}", groupKey])!;
    Require(empty["kind"]!.GetValue<string>() == "empty" && empty["remainingBatches"]!.GetValue<int>() == 0 && empty["remainingFaces"]!.GetValue<int>() == 0,
        $"Expected empty batch once all candidates are skipped, got {empty.ToJsonString()}.");
  }

  private static void GroupIdScopedBatchReturnsViewportSizedClusterWithFollowingAndTogetherConflicts()
  {
    using var library = new FaceTestLibrary();
    var uAnna = OrthogonalBasisVector(0);
    var uCluster = OrthogonalBasisVector(1);
    var anna = library.Person("Anna Berg");
    var items = new List<string>();
    var annaRefs = new List<string>();
    for (var i = 0; i < 6; i++)
    {
      var ia = library.AddItem($"gid_anna_{i}", $"2020-01-{(i + 1):D2}T10:00:00");
      items.Add(ia);
      annaRefs.Add(library.AddFace(ia, QuantizedVector(uAnna, seed: 11_000 + i, noise: 0.002)));
    }

    // Add 8 faces of an unnamed cluster across 8 distinct days so maxFaces=4 produces a non-null following anchor.
    var clusterFaces = new List<string>();
    for (var i = 0; i < 8; i++)
    {
      var ic = library.AddItem($"gid_unk_{i}", $"2023-04-{(i + 1):D2}T15:00:00");
      items.Add(ic);
      clusterFaces.Add(library.AddFace(ic, QuantizedVector(uCluster, seed: 11_100 + i, noise: 0.002), x: 0.3));
    }

    // Add a 5-face unnamed cluster across 5 distinct days so answering the first 4 faces leaves a 1-face singleton remainder!
    var uFive = OrthogonalBasisVector(3);
    var fiveClusterFaces = new List<string>();
    for (var i = 0; i < 5; i++)
    {
      var ifive = library.AddItem($"gid_five_{i}", $"2023-05-{(i + 1):D2}T15:00:00");
      items.Add(ifive);
      fiveClusterFaces.Add(library.AddFace(ifive, QuantizedVector(uFive, seed: 11_300 + i, noise: 0.002), x: 0.3));
    }

    // Add a second cluster that resembles Anna (~0.62) AND appears on 3 photos where Anna is already named on another face -> together conflict!
    var conflictItems = new List<string>();
    var conflictFaces = new List<string>();
    for (var i = 0; i < 4; i++)
    {
      var ix = library.AddItem($"gid_conf_{i}", $"2024-06-{(i + 1):D2}T12:00:00");
      items.Add(ix);
      var res = OrthogonalBasisVector(2);
      var likeAnna = CombineUnit((uAnna, 0.62), (res, Math.Sqrt(1.0 - (0.62 * 0.62))));
      conflictFaces.Add(library.AddFace(ix, QuantizedVector(likeAnna, seed: 11_200 + i, noise: 0.002), x: 0.25));
      if (i < 3)
      {
        annaRefs.Add(library.AddFace(ix, QuantizedVector(uAnna, seed: 11_250 + i, noise: 0.002), x: 0.75));
        conflictItems.Add(ix);
      }
    }

    // Add unrelated Ben reference faces and high-likeness Ben suggestions so partial cluster naming tests prove
    // groupId NEVER leaks Ben's global suggestion queue into a group-scoped batch.
    var uBen = OrthogonalBasisVector(4);
    var ben = library.Person("Ben Dahl");
    var benRefs = new List<string>();
    for (var i = 0; i < 6; i++)
    {
      var ib = library.AddItem($"gid_ben_ref_{i}", $"2020-02-{(i + 1):D2}T10:00:00");
      items.Add(ib);
      benRefs.Add(library.AddFace(ib, QuantizedVector(uBen, seed: 11_400 + i, noise: 0.002)));
    }
    var benGlobalSuggestions = new HashSet<string>(StringComparer.Ordinal);
    for (var i = 0; i < 4; i++)
    {
      var isugg = library.AddItem($"gid_ben_sugg_{i}", $"2022-03-{(i + 1):D2}T10:00:00");
      items.Add(isugg);
      var res = OrthogonalBasisVector(5 + i);
      var likeBen = CombineUnit((uBen, 0.72), (res, Math.Sqrt(1.0 - (0.72 * 0.72))));
      benGlobalSuggestions.Add(library.AddFace(isugg, QuantizedVector(likeBen, seed: 11_450 + i, noise: 0.001)));
    }

    library.Run("faces.assign", new { personId = anna }, annaRefs.ToArray());
    library.Run("faces.assign", new { personId = ben }, benRefs.ToArray());
    library.Sweep(items.ToArray());

    // 1. Scoped groupId batch clamps strictly to maxFaces=4 and provides a following faceId anchor for pagination.
    var scoped = library.Queries.NextReviewBatch(maxFaces: 4, groupId: clusterFaces[0])!;
    Require(scoped["kind"]!.GetValue<string>() == "unnamed", $"Expected unnamed batch for groupId, got {scoped.ToJsonString()}.");
    var scopedTiles = scoped["tiles"]!.AsArray();
    Require(scopedTiles.Count == 4, $"Expected maxFaces=4 to bound scoped groupId batch to 4 tiles, got {scopedTiles.Count}.");
    var groupObj = scoped["group"]!.AsObject();
    Require(groupObj["tileCount"]!.GetValue<int>() == 8, $"Expected full cluster tileCount=8, got {groupObj["tileCount"]}.");
    var following = groupObj["following"]?.GetValue<string>();
    var returnedIds = scopedTiles.Select(t => t!["faceId"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
    Require(!string.IsNullOrEmpty(following) && !returnedIds.Contains(following),
        $"Expected non-empty following faceId outside returned batch, got {following}.");

    // 2. Skipping the scoped groupId returns kind="empty".
    var skippedKey = scoped["batchKey"]!.GetValue<string>();
    var empty = library.Queries.NextReviewBatch(maxFaces: 4, groupId: clusterFaces[0], skippedKeys: [skippedKey])!;
    Require(empty["kind"]!.GetValue<string>() == "empty", $"Expected empty batch when scoped groupId is skipped, got {empty.ToJsonString()}.");

    // 3. Unknown groupId returns null (mapped to 404 group_not_found by endpoint).
    Require(library.Queries.NextReviewBatch(maxFaces: 4, groupId: "face_does_not_exist") is null,
        "Unknown groupId must return null.");

    // 4. Conflict cluster preserves Anna's together conflict reason with exact conflicting minnexItemIds!
    var conflictBatch = library.Queries.NextReviewBatch(maxFaces: 24, groupId: conflictFaces[0])!;
    Require(conflictBatch["kind"]!.GetValue<string>() == "unnamed", $"Expected unnamed batch for conflict cluster, got {conflictBatch.ToJsonString()}.");
    var annaCandidate = conflictBatch["candidates"]!.AsArray()
        .FirstOrDefault(c => c!["personId"]!.GetValue<string>() == anna)?.AsObject();
    Require(annaCandidate is not null, $"Expected Anna in conflict cluster candidates, got {conflictBatch["candidates"]!.ToJsonString()}.");
    var togetherReason = annaCandidate!["reasons"]!.AsArray()
        .FirstOrDefault(r => r!["kind"]!.GetValue<string>() == "together")?.AsObject();
    Require(togetherReason is not null, $"Expected together conflict reason on Anna candidate, got {annaCandidate.ToJsonString()}.");
    var conflictReasonItems = togetherReason!["minnexItemIds"]!.AsArray().Select(n => n!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
    Require(conflictItems.All(conflictReasonItems.Contains),
        $"Expected together conflict to list all 3 conflicting photo IDs, got {togetherReason.ToJsonString()}.");

    // 5. Real multi-page pagination when page 1 is marked Not a face: remaining 4 faces stay in the unnamed cluster!
    library.Run("faces.markNotFace", new { }, returnedIds.ToArray(), surface: "face_review");
    var page2 = library.Queries.NextReviewBatch(maxFaces: 4, groupId: following)!;
    Require(page2["kind"]!.GetValue<string>() == "unnamed", $"Expected second unnamed page for following anchor, got {page2.ToJsonString()}.");
    var page2Ids = page2["tiles"]!.AsArray().Select(t => t!["faceId"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
    Require(page2Ids.Count == 4 && page2Ids.All(id => !returnedIds.Contains(id)),
        $"Expected 4 distinct remaining unnamed faces on page 2, got {page2.ToJsonString()}.");
    Require(page2["group"]!["following"] is null, "Second page of 8-face cluster has no further following anchor.");

    // 6. Singleton remainder pagination: 5-face cluster paged with maxFaces=4 -> marking 4 as Not a face leaves
    // 1 free unnamed face (dropped from 2+-face UnknownFaceGroup listings), which NextReviewBatch(groupId: following)
    // MUST still serve (never 404) until that 5th face is answered!
    var fivePage1 = library.Queries.NextReviewBatch(maxFaces: 4, groupId: fiveClusterFaces[0])!;
    var fivePage1Ids = fivePage1["tiles"]!.AsArray().Select(t => t!["faceId"]!.GetValue<string>()).ToArray();
    var fiveFollowing = fivePage1["group"]!["following"]?.GetValue<string>();
    Require(fivePage1Ids.Length == 4 && !string.IsNullOrEmpty(fiveFollowing),
        $"Expected 4 tiles + following anchor on 5-face cluster, got {fivePage1.ToJsonString()}.");

    library.Run("faces.markNotFace", new { }, fivePage1Ids, surface: "face_review");
    var fivePage2 = library.Queries.NextReviewBatch(maxFaces: 4, groupId: fiveFollowing);
    Require(fivePage2 is not null && fivePage2["kind"]!.GetValue<string>() == "unnamed",
        $"Expected 1-face singleton remainder batch after clearing first 4 of 5, got {fivePage2?.ToJsonString() ?? "null"}.");
    var fivePage2Ids = fivePage2!["tiles"]!.AsArray().Select(t => t!["faceId"]!.GetValue<string>()).ToArray();
    Require(fivePage2Ids.Length == 1 && fivePage2Ids[0] == fiveFollowing && fivePage2["group"]!["following"] is null,
        $"Expected final singleton tile {fiveFollowing} with null following, got {fivePage2.ToJsonString()}.");

    // Once that 5th face is also answered, requesting its groupId now returns null (404 group_not_found).
    var cora = library.Person("Cora Holm");
    library.Run("faces.assign", new { personId = cora }, fivePage2Ids, surface: "face_review");
    Require(library.Queries.NextReviewBatch(maxFaces: 4, groupId: fiveFollowing) is null,
        "Once the final singleton remainder face is answered, groupId must return null (404).");

    // 7. Naming 3 of 4 remaining cluster faces to Ben keeps groupId strictly scoped to the 4th leftover cluster face
    // as an unnamed batch (with Ben suggested as a candidate) and NEVER leaks Ben's unrelated global suggestions!
    var page2List = page2Ids.ToArray();
    library.Run("faces.assign", new { personId = ben }, page2List.Take(3).ToArray(), surface: "face_review");
    var leftover = page2List[3];
    var remainder = library.Queries.NextReviewBatch(maxFaces: 4, groupId: leftover);
    Require(remainder is not null && remainder["kind"]!.GetValue<string>() == "unnamed",
        $"Expected remaining cluster face after partial naming to stay an unnamed group-scoped batch, got {remainder?.ToJsonString() ?? "null"}.");
    var remainderTileIds = remainder!["tiles"]!.AsArray().Select(t => t!["faceId"]!.GetValue<string>()).ToArray();
    Require(remainderTileIds.Length == 1 && remainderTileIds[0] == leftover,
        $"Expected groupId batch to contain ONLY leftover face {leftover}, got [{string.Join(", ", remainderTileIds)}].");
    Require(!remainderTileIds.Any(benGlobalSuggestions.Contains),
        $"groupId batch must never leak Ben's unrelated global suggestions, got [{string.Join(", ", remainderTileIds)}].");
    Require(remainder["candidates"]!.AsArray().Any(c => c!["personId"]!.GetValue<string>() == ben),
        $"Expected Ben to be suggested as a candidate for leftover face {leftover}, got {remainder["candidates"]!.ToJsonString()}.");
    library.Run("faces.assign", new { personId = ben }, [leftover], surface: "face_review");
    Require(library.Queries.NextReviewBatch(maxFaces: 4, groupId: leftover) is null,
        "After naming the final leftover cluster face, groupId returns null (404).");
  }

  private static void LiveRescoringReflectsAssignRejectAndUndoImmediately()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(2603);
    faces.LookAlike("anna-sugg", "anna", 0.56);
    var anna = library.Person("Anna Berg");
    var items = new List<string>();
    var annaRefs = new List<string>();
    for (var i = 0; i < 6; i++)
    {
      var ia = library.AddItem($"ref_{i}", $"2020-06-{(i + 1):D2}T10:00:00");
      items.Add(ia);
      annaRefs.Add(library.AddFace(ia, faces.Face("anna", 0.02)));
    }

    for (var i = 0; i < 6; i++)
    {
      var sItem = library.AddItem($"sugg_{i}", $"2022-07-{(i + 1):D2}T10:00:00");
      items.Add(sItem);
      library.AddFace(sItem, faces.Face("anna-sugg", 0.015));
    }

    library.Run("faces.assign", new { personId = anna }, annaRefs.ToArray());
    library.Sweep(items.ToArray());

    var batch1 = library.Queries.NextReviewBatch(maxFaces: 4, personId: anna)!;
    var batch1Ids = batch1["tiles"]!.AsArray().Select(tile => tile!["faceId"]!.GetValue<string>()).ToArray();
    Require(batch1Ids.Length == 4, "Scoped batch deals 4 suggested faces.");

    // Confirm first 3 and reject 4th in ONE undoable group.
    var group = "review-batch-test-group";
    library.Run("faces.assign", new { personId = anna }, batch1Ids.Take(3).ToArray(), surface: "face_review", group: group);
    library.Run("faces.takeAway", new { personId = anna }, batch1Ids.Skip(3).ToArray(), surface: "face_review", group: group);

    // Next batch immediately excludes all 4 answered faces without any rebuild delay.
    var batch2 = library.Queries.NextReviewBatch(maxFaces: 4, personId: anna)!;
    if (batch2["kind"]!.GetValue<string>() == "named")
    {
      var batch2Ids = batch2["tiles"]!.AsArray().Select(tile => tile!["faceId"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
      Require(batch1Ids.All(id => !batch2Ids.Contains(id)), "Answered and rejected faces never reappear on the next batch.");
    }

    // Undo restores the 4 faces back into the next review batch immediately.
    library.Run("undo", new { group }, Array.Empty<string>(), surface: "face_review");
    var restored = library.Queries.NextReviewBatch(maxFaces: 6, personId: anna)!;
    var restoredIds = restored["tiles"]!.AsArray().Select(tile => tile!["faceId"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
    Require(batch1Ids.All(restoredIds.Contains), "Undoing the batch group restores all 4 faces immediately.");
  }

  private static void HighConfidenceBatchesAndRecurringClustersOutrankHighPhotoCountMeTailGuesses()
  {
    using var library = new FaceTestLibrary();
    var anna = library.Person("Anna Berg");
    var ben = library.Person("Ben Dahl");
    var cora = library.Person("Cora Holm");

    // Make Anna "Me", favourite, in a social circle, and present in 10,000+ photos.
    library.Run("people.setMe", new { }, [anna], surface: "person_page");
    library.Run("people.update", new { favourite = true, circles = new[] { "Family" } }, [anna], surface: "person_page");
    SeedManualPhotoHistory(library, anna, 10_050);

    var uAnna = OrthogonalBasisVector(0);
    var uBen = OrthogonalBasisVector(1);
    var uCora = OrthogonalBasisVector(2);
    var uStranger = OrthogonalBasisVector(3);

    var items = new List<string>();
    var annaRefs = new List<string>();
    var benRefs = new List<string>();
    var coraRefs = new List<string>();

    // Give Anna 12 reference faces (< 32 neighbour window, and giving her <30 refBoost on top of Me + Favourite + 10,000+ photos!),
    // Cora 6 reference faces, and Ben 6 reference faces.
    for (var i = 0; i < 12; i++)
    {
      var item = library.AddItem($"me_ref_{i}", $"2019-{(i % 12 + 1):D2}-{(i % 27 + 1):D2}T09:00:00");
      items.Add(item);
      annaRefs.Add(library.AddFace(item, QuantizedVector(uAnna, seed: 100 + i, noise: 0.003)));
    }

    for (var i = 0; i < 6; i++)
    {
      var item = library.AddItem($"cora_ref_{i}", $"2019-06-{(i + 1):D2}T10:00:00");
      items.Add(item);
      coraRefs.Add(library.AddFace(item, QuantizedVector(uCora, seed: 200 + i, noise: 0.003)));
    }

    for (var i = 0; i < 6; i++)
    {
      var item = library.AddItem($"ben_ref_{i}", $"2019-07-{(i + 1):D2}T10:00:00");
      items.Add(item);
      benRefs.Add(library.AddFace(item, QuantizedVector(uBen, seed: 300 + i, noise: 0.003)));
    }

    // Negative case: Anna (Me with 10,000+ photos) has a full batch of 24 remaining borderline ~0.47-similarity faces
    // that also resemble Cora (~0.40, clearing the 0.45 suggestion floor & 0.05 margin while still penalized < 0.12).
    for (var i = 0; i < 24; i++)
    {
      var item = library.AddItem($"me_tail_{i}", $"2021-{(i % 12 + 1):D2}-{(i % 25 + 1):D2}T14:00:00");
      items.Add(item);
      var residual = DisjointSlotVector(startDim: 160 + (i * 10), length: 10);
      var contested = CombineUnit((uAnna, 0.490), (uCora, 0.415), (residual, Math.Sqrt(1.0 - (0.490 * 0.490) - (0.415 * 0.415))));
      library.AddFace(item, QuantizedVector(contested, seed: 2_000 + i, noise: 0.0));
    }

    // Ben (no prominence, only 6 photos) has just 4 strong ~0.82-similarity faces.
    for (var i = 0; i < 4; i++)
    {
      var item = library.AddItem($"ben_strong_{i}", $"2022-08-{(i + 1):D2}T12:00:00");
      items.Add(item);
      var residual = OrthogonalTailVector(seed: 3_000 + i, startDim: 240);
      var strong = CombineUnit((uBen, 0.82), (residual, Math.Sqrt(1.0 - (0.82 * 0.82))));
      library.AddFace(item, QuantizedVector(strong, seed: 3_500 + i, noise: 0.002));
    }

    // Clear recurring unnamed cluster across 5 distinct days (7 photos).
    for (var i = 0; i < 7; i++)
    {
      var day = (i % 5) + 1;
      var item = library.AddItem($"recurring_unk_{i}", $"2023-09-{day:D2}T16:{i:D2}:00");
      items.Add(item);
      library.AddFace(item, QuantizedVector(uStranger, seed: 4_000 + i, noise: 0.004));
    }

    library.Run("faces.assign", new { personId = anna }, annaRefs.ToArray());
    library.Run("faces.assign", new { personId = ben }, benRefs.ToArray());
    library.Run("faces.assign", new { personId = cora }, coraRefs.ToArray());
    library.Sweep(items.ToArray());

    var annaProfile = library.Queries.Get(anna)!;
    var annaPhotoCount = annaProfile["photoCount"]!.GetValue<int>();
    Require(annaPhotoCount >= 10_000, $"Expected Anna (Me) to have >= 10,000 photos, got {annaPhotoCount}.");

    // 1. Ben's 4 strong (~0.82) faces rank ahead of Anna's 24 weak/contested (~0.41) faces despite Anna's 10,000+ photos + Me + Favourite.
    var first = library.Queries.NextReviewBatch(maxFaces: 24)!;
    Require(first["kind"]!.GetValue<string>() == "named" && first["person"]!["id"]!.GetValue<string>() == ben,
        $"Expected strong 0.82 batch for Ben ahead of 10,000-photo Me weak tail, got {first.ToJsonString()}.");

    // 2. Skipping Ben surfaces the clear 5-day recurring unnamed cluster ahead of Anna's weak/contested tail batch.
    var second = library.Queries.NextReviewBatch(maxFaces: 24, skippedKeys: [$"person:{ben}"])!;
    Require(second["kind"]!.GetValue<string>() == "unnamed",
        $"Expected clear multi-day unnamed cluster ahead of 10,000-photo Me weak tail, got {second.ToJsonString()}.");
    var unnamedKey = second["batchKey"]!.GetValue<string>();

    // 3. Skipping both Ben and the unnamed cluster deals Anna's contested tail batch with real similarity + Cora runner-up.
    var third = library.Queries.NextReviewBatch(maxFaces: 24, skippedKeys: [$"person:{ben}", unnamedKey])!;
    Require(third["kind"]!.GetValue<string>() == "named" && third["person"]!["id"]!.GetValue<string>() == anna,
        $"Expected Anna's remaining tail batch third, got {third.ToJsonString()}.");
    var tailTiles = third["tiles"]!.AsArray();
    Require(tailTiles.Count == 24, $"Expected full 24-tile tail batch for Anna, got {tailTiles.Count}.");
    foreach (var tile in tailTiles)
    {
      var likeness = tile!["likeness"]!.GetValue<double>();
      Require(likeness is >= 0.45 and < 0.50, $"Expected real ~0.46 similarity on tail tile, got {likeness}.");
      Require(tile["looksLike"]?["personId"]?.GetValue<string>() == cora,
          $"Expected borderline tail tile to report Cora as runner-up, got {tile["looksLike"]?.ToJsonString()}.");
    }
  }

  private static void GroupExpandedTilesReportRealSimilarityAndBoundsAndCancellationHold()
  {
    using var library = new FaceTestLibrary();
    var anna = library.Person("Anna Berg");
    var cora = library.Person("Cora Holm");

    var uAnna1 = OrthogonalBasisVector(0);
    var uAnna2 = OrthogonalBasisVector(1);
    var uCora = OrthogonalBasisVector(2);
    var uGroupCore = OrthogonalBasisVector(3);

    var items = new List<string>();
    var annaRefs = new List<string>();
    var coraRefs = new List<string>();

    // Give Anna 3 refs along uAnna1 and 3 refs along uAnna2 so Average(anna) = (uAnna1 + uAnna2) / sqrt(2).
    for (var i = 0; i < 3; i++)
    {
      var ia1 = library.AddItem($"g_aref1_{i}", $"2020-01-{(i + 1):D2}T10:00:00");
      items.Add(ia1);
      annaRefs.Add(library.AddFace(ia1, QuantizedVector(uAnna1, seed: 5_000 + i, noise: 0.002)));

      var ia2 = library.AddItem($"g_aref2_{i}", $"2020-01-{(i + 10):D2}T10:00:00");
      items.Add(ia2);
      annaRefs.Add(library.AddFace(ia2, QuantizedVector(uAnna2, seed: 5_050 + i, noise: 0.002)));
    }

    for (var i = 0; i < 6; i++)
    {
      var ic = library.AddItem($"g_cref_{i}", $"2020-02-{(i + 1):D2}T10:00:00");
      items.Add(ic);
      coraRefs.Add(library.AddFace(ic, QuantizedVector(uCora, seed: 5_100 + i, noise: 0.002)));
    }

    // 6 group seed faces without direct suggestions (top-3 to uAnna1/uAnna2 is 0.345 vs 0.315 to Cora -> margin 0.03 < 0.05),
    // while cosine to Average(anna) is (0.345 + 0.345) / sqrt(2) = 0.488.
    for (var i = 0; i < 6; i++)
    {
      var leadItem = library.AddItem($"g_lead_{i}", $"2021-03-{(i + 1):D2}T11:00:00");
      items.Add(leadItem);
      var memberUnique = DisjointSlotVector(startDim: 128 + (i * 4), length: 4);
      var rem = Math.Sqrt(1.0 - (0.345 * 0.345) - (0.345 * 0.345) - (0.315 * 0.315) - (0.65 * 0.65));
      var leadVec = CombineUnit((uAnna1, 0.345), (uAnna2, 0.345), (uCora, 0.315), (uGroupCore, 0.65), (memberUnique, rem));
      library.AddFace(leadItem, QuantizedVector(leadVec, seed: 5_200 + i, noise: 0.0));
    }

    // 6 slightly weaker group tail faces (px=34, >=32 group join floor and <36 direct suggestion floor) that join the same group:
    // real cosine to Average(anna) is ~0.46, clearing the 0.45 uncontested gate over Cora at ~0.36.
    for (var i = 0; i < 6; i++)
    {
      var groupTailItem = library.AddItem($"g_tail_{i}", $"2021-04-{(i + 1):D2}T11:00:00");
      items.Add(groupTailItem);
      var memberUnique = DisjointSlotVector(startDim: 152 + (i * 4), length: 4);
      var rem = Math.Sqrt(1.0 - (0.338 * 0.338) - (0.338 * 0.338) - (0.380 * 0.380) - (0.65 * 0.65));
      var tailVec = CombineUnit((uAnna1, 0.338), (uAnna2, 0.338), (uCora, 0.380), (uGroupCore, 0.65), (memberUnique, rem));
      library.AddFace(groupTailItem, QuantizedVector(tailVec, seed: 5_300 + i, noise: 0.0), px: 34);
    }

    // Add 40 direct suggestions for Anna (0.55 along uAnna1 -> margin > 0.20) so total tiles (40 + 12 = 52) > MaxReviewBatchFaces (48).
    for (var i = 0; i < 40; i++)
    {
      var extraItem = library.AddItem($"g_extra_{i}", $"2022-{(i % 12 + 1):D2}-{(i % 25 + 1):D2}T13:00:00");
      items.Add(extraItem);
      var extraResidual = DisjointSlotVector(startDim: 180 + (i * 8), length: 8);
      var extraVec = CombineUnit((uAnna1, 0.55), (extraResidual, Math.Sqrt(1.0 - (0.55 * 0.55))));
      library.AddFace(extraItem, QuantizedVector(extraVec, seed: 6_500 + i, noise: 0.0));
    }

    library.Run("faces.assign", new { personId = anna }, annaRefs.ToArray());
    library.Run("faces.assign", new { personId = cora }, coraRefs.ToArray());
    library.Sweep(items.ToArray());

    // Upper bound clamp: maxFaces=500 clamps strictly to MaxReviewBatchFaces (48) even when > 48 tiles exist.
    var maxClamped = library.Queries.NextReviewBatch(maxFaces: 500, personId: anna)!;
    var allReturned = maxClamped["tiles"]!.AsArray();
    Require(maxClamped["totalSuggestedForPerson"]!.GetValue<int>() > PeopleQueries.MaxReviewBatchFaces,
        $"Fixture must exceed MaxReviewBatchFaces to exercise upper-bound clamping, got {maxClamped["totalSuggestedForPerson"]}.");
    Require(allReturned.Count == PeopleQueries.MaxReviewBatchFaces,
        $"Expected maxFaces=500 to clamp to {PeopleQueries.MaxReviewBatchFaces}, got {allReturned.Count}.");

    // Verify group-expanded tiles exist and report real cosine similarity (both ~0.49 leads and ~0.46 tails, never hardcoded 0.55).
    var groupTiles = allReturned
        .Where(tile => tile!["source"]!.GetValue<string>() == "group")
        .ToList();
    Require(groupTiles.Count >= 6, $"Expected group-expanded tiles in batch, got {groupTiles.Count}.");
    foreach (var tile in groupTiles)
    {
      var likeness = tile!["likeness"]!.GetValue<double>();
      Require(Math.Abs(likeness - 0.55) > 0.03 && likeness is >= 0.45 and < 0.52,
          $"Expected group-expanded tile to report real computed cosine similarity (never 0.55), got {likeness}.");
    }
    var lowGroupTiles = groupTiles.Where(tile => tile!["likeness"]!.GetValue<double>() is >= 0.45 and < 0.492).ToList();
    Require(lowGroupTiles.Count >= 2,
        $"Expected ~0.46 group-expanded tail tiles in batch, got [{string.Join(", ", groupTiles.Select(t => t!["likeness"]!.ToJsonString()))}].");

    // Cancellation propagation: pre-cancelled token aborts cleanly with OperationCanceledException.
    using var cts = new CancellationTokenSource();
    cts.Cancel();
    var threwCancel = false;
    try
    {
      _ = library.Queries.NextReviewBatch(maxFaces: 24, cancellationToken: cts.Token);
    }
    catch (OperationCanceledException)
    {
      threwCancel = true;
    }

    Require(threwCancel, "Pre-cancelled CancellationToken must throw OperationCanceledException rather than returning partial results.");
  }

  private static void AnimalReviewBatchMeasuresRealPetSimilarityAndRunnerUp()
  {
    using var library = new FaceTestLibrary();
    var mimi = library.Run("pets.create", new { name = "Mimi", species = "cat" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var cleo = library.Run("pets.create", new { name = "Cleo", species = "cat" }, surface: "people_page").Created["personId"]!.GetValue<string>();

    const int animalDim = Minnex.Photos.Sidecar.People.FaceLearningSet.AnimalDimensions;
    static float[] AnimalSlot(int startDim, int length)
    {
      var v = new float[animalDim];
      var val = (float)(1.0 / Math.Sqrt(length));
      for (var i = 0; i < length; i++)
      {
        v[startDim + i] = (i % 2 == 0) ? val : -val;
      }

      return v;
    }

    static float[] CombineAnimal(params (float[] Vector, double Weight)[] parts)
    {
      var sum = new float[animalDim];
      double normSq = 0;
      for (var d = 0; d < animalDim; d++)
      {
        double acc = 0;
        foreach (var (vec, weight) in parts)
        {
          acc += vec[d] * weight;
        }

        sum[d] = (float)acc;
        normSq += acc * acc;
      }

      var inv = (float)(1.0 / Math.Sqrt(normSq));
      for (var d = 0; d < animalDim; d++)
      {
        sum[d] *= inv;
      }

      return sum;
    }

    var uMimi = AnimalSlot(0, 32);
    var uCleo = AnimalSlot(32, 32);
    var items = new List<string>();
    var mimiRefs = new List<string>();
    var cleoRefs = new List<string>();

    for (var i = 0; i < 4; i++)
    {
      var im = library.AddItem($"cat_mref_{i}", $"2021-01-{(i + 1):D2}T10:00:00");
      items.Add(im);
      mimiRefs.Add(library.AddAnimalFace(im, "cat", QuantizedVector(uMimi, 8_000 + i, 0.002)));

      var ic = library.AddItem($"cat_cref_{i}", $"2021-02-{(i + 1):D2}T10:00:00");
      items.Add(ic);
      cleoRefs.Add(library.AddAnimalFace(ic, "cat", QuantizedVector(uCleo, 8_100 + i, 0.002)));
    }

    for (var i = 0; i < 4; i++)
    {
      var isugg = library.AddItem($"cat_msugg_{i}", $"2022-03-{(i + 1):D2}T10:00:00");
      items.Add(isugg);
      var res = AnimalSlot(64 + (i * 8), 8);
      var vec = CombineAnimal((uMimi, 0.61), (uCleo, 0.42), (res, Math.Sqrt(1.0 - (0.61 * 0.61) - (0.42 * 0.42))));
      library.AddAnimalFace(isugg, "cat", QuantizedVector(vec, 8_200 + i, 0.0));
    }

    library.Run("faces.assign", new { personId = mimi }, mimiRefs.ToArray());
    library.Run("faces.assign", new { personId = cleo }, cleoRefs.ToArray());
    library.Sweep(items.ToArray());

    var batch = library.Queries.NextReviewBatch(maxFaces: 24)!;
    Require(batch["kind"]!.GetValue<string>() == "named" && batch["person"]!["id"]!.GetValue<string>() == mimi,
        $"Expected animal review batch for Mimi, got {batch.ToJsonString()}.");
    Require(batch["person"]!["kind"]!.GetValue<string>() == "animal", "Animal review batch reports person.kind == 'animal'.");
    var tiles = batch["tiles"]!.AsArray();
    Require(tiles.Count == 4, $"Expected 4 animal suggestion tiles, got {tiles.Count}.");
    foreach (var tile in tiles)
    {
      var likeness = tile!["likeness"]!.GetValue<double>();
      Require(likeness is > 0.57 and < 0.65 && Math.Abs(likeness - 0.55) > 0.03,
          $"Expected real ~0.61 animal cosine similarity (not 0.55), got {likeness}.");
      Require(tile["looksLike"]?["personId"]?.GetValue<string>() == cleo,
          $"Expected Cleo as animal runner-up via PersonScores, got {tile["looksLike"]?.ToJsonString()}.");
    }
  }

  private static async Task HttpReviewBatchEndpointServesConfidenceRankingAndRejectsInvalidInputsAsync()
  {
    string tempDbCopy = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "minnex.photos", "review-http", Guid.NewGuid().ToString("N"));
    var dbFolder = System.IO.Path.Combine(tempDbCopy, "db");
    var sourceFolder = System.IO.Path.Combine(tempDbCopy, "library");
    Directory.CreateDirectory(dbFolder);
    Directory.CreateDirectory(sourceFolder);
    var targetDbPath = System.IO.Path.Combine(dbFolder, LibraryLocation.DatabaseFileName);

    string anna;
    string ben;
    string unknownClusterFace;
    using (var seed = new FaceTestLibrary())
    {
      anna = seed.Person("Anna Berg");
      ben = seed.Person("Ben Dahl");
      seed.Run("people.setMe", new { }, [anna], surface: "person_page");
      seed.Run("people.update", new { favourite = true }, [anna], surface: "person_page");

      var uAnna = OrthogonalBasisVector(0);
      var uBen = OrthogonalBasisVector(1);
      var uCora = OrthogonalBasisVector(2);
      var uUnknown = OrthogonalBasisVector(3);
      var cora = seed.Person("Cora Holm");

      var items = new List<string>();
      var annaRefs = new List<string>();
      var benRefs = new List<string>();
      var coraRefs = new List<string>();
      for (var i = 0; i < 6; i++)
      {
        var ia = seed.AddItem($"http_ar_{i}", $"2020-01-{(i + 1):D2}T10:00:00");
        items.Add(ia);
        annaRefs.Add(seed.AddFace(ia, QuantizedVector(uAnna, 7_000 + i, 0.002)));

        var ib = seed.AddItem($"http_br_{i}", $"2020-02-{(i + 1):D2}T10:00:00");
        items.Add(ib);
        benRefs.Add(seed.AddFace(ib, QuantizedVector(uBen, 7_100 + i, 0.002)));

        var ic = seed.AddItem($"http_cr_{i}", $"2020-03-{(i + 1):D2}T10:00:00");
        items.Add(ic);
        coraRefs.Add(seed.AddFace(ic, QuantizedVector(uCora, 7_200 + i, 0.002)));
      }

      for (var i = 0; i < 6; i++)
      {
        var tailItem = seed.AddItem($"http_atail_{i}", $"2021-05-{(i + 1):D2}T10:00:00");
        items.Add(tailItem);
        var res = DisjointSlotVector(160 + (i * 10), 10);
        var contested = CombineUnit((uAnna, 0.430), (uCora, 0.365), (res, Math.Sqrt(1.0 - (0.430 * 0.430) - (0.365 * 0.365))));
        seed.AddFace(tailItem, QuantizedVector(contested, 7_300 + i, 0.0));
      }

      for (var i = 0; i < 4; i++)
      {
        var strongItem = seed.AddItem($"http_bstrong_{i}", $"2022-06-{(i + 1):D2}T10:00:00");
        items.Add(strongItem);
        var res = DisjointSlotVector(260 + (i * 10), 10);
        var strong = CombineUnit((uBen, 0.82), (res, Math.Sqrt(1.0 - (0.82 * 0.82))));
        seed.AddFace(strongItem, QuantizedVector(strong, 7_400 + i, 0.0));
      }

      unknownClusterFace = "";
      for (var i = 0; i < 6; i++)
      {
        var unkItem = seed.AddItem($"http_unk_{i}", $"2023-08-{(i + 1):D2}T12:00:00");
        items.Add(unkItem);
        var fid = seed.AddFace(unkItem, QuantizedVector(uUnknown, 7_500 + i, 0.002));
        if (i == 0) unknownClusterFace = fid;
      }

      seed.Run("faces.assign", new { personId = anna }, annaRefs.ToArray());
      seed.Run("faces.assign", new { personId = ben }, benRefs.ToArray());
      seed.Run("faces.assign", new { personId = cora }, coraRefs.ToArray());
      seed.Sweep(items.ToArray());

      using (var conn = seed.Open())
      using (var checkpoint = conn.CreateCommand())
      {
        checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        checkpoint.ExecuteNonQuery();
      }

      File.Copy(seed.Path, targetDbPath, overwrite: true);
    }

    using var sidecar = await IntentSidecarProcess.StartAsync(targetDbPath, sourceFolder);
    try
    {
      // 1. Production HTTP endpoint deals high-confidence Ben batch ahead of Me's contested tail batch.
      using var okResp = await sidecar.Http.PostAsJsonAsync("/api/app/people/review-batch", new { maxFaces = 24 });
      Require(okResp.StatusCode == HttpStatusCode.OK, $"Expected 200 OK from /api/app/people/review-batch, got {okResp.StatusCode}.");
      var okJson = JsonNode.Parse(await okResp.Content.ReadAsStringAsync())!.AsObject();
      Require(okJson["kind"]!.GetValue<string>() == "named" && okJson["person"]!["id"]!.GetValue<string>() == ben,
          $"Expected HTTP endpoint to deal Ben first, got {okJson.ToJsonString()}.");

      // 2. Negative case: unknown personId returns 404 person_not_found rather than coercing to kind="empty".
      using var notFoundResp = await sidecar.Http.PostAsJsonAsync("/api/app/people/review-batch", new { maxFaces = 24, personId = "person_nonexistent" });
      Require(notFoundResp.StatusCode == HttpStatusCode.NotFound, $"Expected 404 for unknown personId, got {notFoundResp.StatusCode}.");

      // 3. Negative case: oversized skippedKeys (> MaxSkippedBatchKeys) returns 400 validation error.
      var tooManySkipped = Enumerable.Range(0, PeopleQueries.MaxSkippedBatchKeys + 1).Select(i => $"person:p_{i}").ToArray();
      using var badResp = await sidecar.Http.PostAsJsonAsync("/api/app/people/review-batch", new { maxFaces = 24, skippedKeys = tooManySkipped });
      Require(badResp.StatusCode == HttpStatusCode.BadRequest, $"Expected 400 for oversized skippedKeys, got {badResp.StatusCode}.");

      // 4. Positive groupId case: returns bounded unnamed batch scoped to that cluster with following anchor.
      using var groupResp = await sidecar.Http.PostAsJsonAsync("/api/app/people/review-batch", new { maxFaces = 4, groupId = unknownClusterFace });
      Require(groupResp.StatusCode == HttpStatusCode.OK, $"Expected 200 OK for scoped groupId, got {groupResp.StatusCode}.");
      var groupJson = JsonNode.Parse(await groupResp.Content.ReadAsStringAsync())!.AsObject();
      Require(groupJson["kind"]!.GetValue<string>() == "unnamed" && groupJson["tiles"]!.AsArray().Count == 4,
          $"Expected 4-tile unnamed batch for groupId, got {groupJson.ToJsonString()}.");
      Require(!string.IsNullOrEmpty(groupJson["group"]!["following"]?.GetValue<string>()),
          $"Expected following anchor for 6-face cluster capped at 4, got {groupJson["group"]!.ToJsonString()}.");

      // 5. Negative groupId cases: unknown groupId -> 404 group_not_found; empty/non-string/combined with personId -> 400.
      using var missingGroupResp = await sidecar.Http.PostAsJsonAsync("/api/app/people/review-batch", new { maxFaces = 4, groupId = "face_nonexistent" });
      Require(missingGroupResp.StatusCode == HttpStatusCode.NotFound, $"Expected 404 for unknown groupId, got {missingGroupResp.StatusCode}.");
      var missingGroupJson = JsonNode.Parse(await missingGroupResp.Content.ReadAsStringAsync())!.AsObject();
      Require(missingGroupJson["error"]!["code"]!.GetValue<string>() == "group_not_found",
          $"Expected group_not_found error code, got {missingGroupJson.ToJsonString()}.");

      using var blankGroupResp = await sidecar.Http.PostAsJsonAsync("/api/app/people/review-batch", new { maxFaces = 4, groupId = "   " });
      Require(blankGroupResp.StatusCode == HttpStatusCode.BadRequest, $"Expected 400 for blank groupId, got {blankGroupResp.StatusCode}.");

      using var nonStringGroupResp = await sidecar.Http.PostAsJsonAsync("/api/app/people/review-batch", new { maxFaces = 4, groupId = 123 });
      Require(nonStringGroupResp.StatusCode == HttpStatusCode.BadRequest, $"Expected 400 for non-string groupId, got {nonStringGroupResp.StatusCode}.");

      using var bothIdsResp = await sidecar.Http.PostAsJsonAsync("/api/app/people/review-batch", new { maxFaces = 4, personId = anna, groupId = unknownClusterFace });
      Require(bothIdsResp.StatusCode == HttpStatusCode.BadRequest, $"Expected 400 when both personId and groupId are set, got {bothIdsResp.StatusCode}.");
    }
    finally
    {
      await sidecar.StopAsync();
    }

    TestFileSystem.DeleteDirectoryWithRetry(tempDbCopy);
  }

  private static void SeedManualPhotoHistory(FaceTestLibrary library, string personId, int count)
  {
    using var connection = library.Open();
    using var transaction = connection.BeginTransaction();
    using var itemCmd = connection.CreateCommand();
    itemCmd.Transaction = transaction;
    itemCmd.CommandText = """
        INSERT INTO minnex_items (id, state, canonical_file_copy_id, display_name, captured_at, captured_at_precision, aspect_ratio, created_at, updated_at)
        VALUES ($id, 'active', $copy, 'hist.jpg', '2018-05-01T12:00:00', 'datetime', 1.5, '2026-09-29T10:00:00.000Z', '2026-09-29T10:00:00.000Z');
        """;
    var itemIdParam = itemCmd.Parameters.Add("$id", Microsoft.Data.Sqlite.SqliteType.Text);
    var copyIdParam = itemCmd.Parameters.Add("$copy", Microsoft.Data.Sqlite.SqliteType.Text);

    using var faceCmd = connection.CreateCommand();
    faceCmd.Transaction = transaction;
    faceCmd.CommandText = """
        INSERT INTO faces (id, minnex_item_id, detection_source, state, box_x, box_y, box_w, box_h, picture_width, picture_height, pixel_scale, px, score, sharpness, yaw, created_at, updated_at)
        VALUES ($fid, $mid, 'manual', 'current', 0.5, 0.5, 0.2, 0.2, 1024, 768, 1, 120, 1.0, 300, 0.0, '2026-09-29T10:00:00.000Z', '2026-09-29T10:00:00.000Z');
        """;
    var faceIdParam = faceCmd.Parameters.Add("$fid", Microsoft.Data.Sqlite.SqliteType.Text);
    var faceItemParam = faceCmd.Parameters.Add("$mid", Microsoft.Data.Sqlite.SqliteType.Text);

    using var ansCmd = connection.CreateCommand();
    ansCmd.Transaction = transaction;
    ansCmd.CommandText = """
        INSERT INTO face_answers (face_id, answer, person_id, change_id)
        VALUES ($fid, 'person', $pid, 'intent_change_seed');
        """;
    var ansFaceParam = ansCmd.Parameters.Add("$fid", Microsoft.Data.Sqlite.SqliteType.Text);
    ansCmd.Parameters.AddWithValue("$pid", personId);

    for (var i = 0; i < count; i++)
    {
      var itemId = $"hist_item_{i:D5}";
      var faceId = $"hist_face_{i:D5}";
      itemIdParam.Value = itemId;
      copyIdParam.Value = $"hist_copy_{i:D5}";
      itemCmd.ExecuteNonQuery();
      faceIdParam.Value = faceId;
      faceItemParam.Value = itemId;
      faceCmd.ExecuteNonQuery();
      ansFaceParam.Value = faceId;
      ansCmd.ExecuteNonQuery();
    }

    transaction.Commit();
  }

  private static float[] OrthogonalBasisVector(int slot) => DisjointSlotVector(slot * 32, 32);

  private static float[] DisjointSlotVector(int startDim, int length)
  {
    var v = new float[512];
    var val = (float)(1.0 / Math.Sqrt(length));
    for (var i = 0; i < length; i++)
    {
      v[startDim + i] = (i % 2 == 0) ? val : -val;
    }

    return v;
  }

  private static float[] OrthogonalTailVector(int seed, int startDim)
  {
    var rng = new Random(seed);
    var v = new float[512];
    double normSq = 0;
    for (var d = startDim; d < 512; d++)
    {
      var x = (rng.NextDouble() * 2.0) - 1.0;
      v[d] = (float)x;
      normSq += x * x;
    }

    var inv = (float)(1.0 / Math.Sqrt(normSq));
    for (var d = startDim; d < 512; d++)
    {
      v[d] *= inv;
    }

    return v;
  }

  private static float[] CombineUnit(params (float[] Vector, double Weight)[] parts)
  {
    var sum = new float[512];
    double normSq = 0;
    for (var d = 0; d < 512; d++)
    {
      double acc = 0;
      foreach (var (vec, weight) in parts)
      {
        acc += vec[d] * weight;
      }

      sum[d] = (float)acc;
      normSq += acc * acc;
    }

    var inv = (float)(1.0 / Math.Sqrt(normSq));
    for (var d = 0; d < 512; d++)
    {
      sum[d] *= inv;
    }

    return sum;
  }

  private static sbyte[] QuantizedVector(float[] unit, int seed, double noise)
  {
    var rng = new Random(seed);
    var noisy = new float[unit.Length];
    for (var d = 0; d < unit.Length; d++)
    {
      noisy[d] = unit[d] + (float)(((rng.NextDouble() * 2.0) - 1.0) * noise);
    }

    var stored = new sbyte[unit.Length];
    Int8EmbeddingSet.Quantize(noisy, stored);
    return stored;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
