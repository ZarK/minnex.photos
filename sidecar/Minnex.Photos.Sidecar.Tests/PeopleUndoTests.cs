using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// FR-03-016: undoing an import (or forgetting faces through a pets-only merge, start-up cleaning, or the
/// post-commit stage guard) removes those faces from the loaded people state, raises <c>people.changed</c>,
/// leaves no stale group or twin references, and requires no restart.
/// </summary>
internal static class PeopleUndoTests
{
  private static readonly DateTimeOffset BaseTime = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);

  public static void Run()
  {
    UndoingAnImportTakesItsFacesOutOfTheLoadedPeopleState();
    UndoingAnImportTakesItsPetFacesOutOfTheLoadedPeopleState();
    FacesOfALaterImportDoNotJoinGroupsOfAnUndoneImport();
    NoGroupFaceIdNamesAGoneFaceAfterAnUndo();
    UndoWhileThePeopleStateLoadsLeavesNoGhosts();
    AnUndoDuringALearnPassIsFollowedByARebuild();
    CancelAndUndoWhileFacesAreFoundLeavesNoGhosts();
    AnUndoThatKeepsPhotosForgetsTheFacesTheyLost();
    AnUndoTakesANamedPersonsFacesOut();
    AnUndoRaisesPeopleChangedWithoutWrites();
    AnUndoRunsOneLearnOfTheLibrary();
    ALibraryWithGroupIdsOfGoneFacesIsPutRightByItsFirstLearn();
    ForgettingRemovedPhotosReadsOnlyTheirFaces();
    AMergeOfPhotosWithOnlyPetFacesTakesTheLostFacesOutOfMemory();
    TheStartCleaningOfGoneRowsTellsTheLoadedPeopleState();
    TheGuardAfterAStageCommitTellsTheLoadedPeopleState();
    PeopleStateLeavesOutFacesOfMinnexItemsThatAreGone();
    Console.WriteLine("People undo tests passed.");
  }

  /// <summary>Test 1: import, learn, undo — UnknownGroups is empty, to name is 0, no listed face answers face_not_found.</summary>
  private static void UndoingAnImportTakesItsFacesOutOfTheLoadedPeopleState()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(101);
    var items = SeedImport(library, "job_a", new[]
    {
      ("a1", "a/IMG_1.jpg", "2026-09-01T10:00:00Z"),
      ("a2", "a/IMG_2.jpg", "2026-09-02T10:00:00Z"),
      ("a3", "a/IMG_3.jpg", "2026-09-03T10:00:00Z"),
      ("a4", "a/IMG_4.jpg", "2026-09-04T10:00:00Z"),
    });
    foreach (var item in items)
    {
      library.AddFace(item, faces.Face("person_a", 0.01));
    }

    library.Sweep(items);
    library.People.RunPending();
    Require(GroupCount(library.Queries.UnknownGroups(minDays: 2, 0, 20, 8)) == 1, "Before undo, the imported faces form a recurring unknown group.");
    Require(Naming(library)["recurringGroups"]!.GetValue<int>() == 1, "Before undo, to name is 1.");

    UndoImport(library, "job_a");
    library.People.RunPending();

    Require(GroupCount(library.Queries.UnknownGroups(minDays: 1, 0, 20, 8)) == 0, "After undo, UnknownGroups is empty.");
    Require(Naming(library)["recurringGroups"]!.GetValue<int>() == 0, "After undo, to name is 0.");
    RequireNoBrokenFaces(library, library.Queries.UnknownGroups(minDays: 1, 0, 20, 8));
  }

  /// <summary>Test 2: the same with animal faces (kind = animal).</summary>
  private static void UndoingAnImportTakesItsPetFacesOutOfTheLoadedPeopleState()
  {
    using var library = new FaceTestLibrary();
    var animals = new SyntheticFaces(102, dimensions: PetSchema.EmbeddingValues);
    var items = SeedImport(library, "job_pets", new[]
    {
      ("p1", "pets/IMG_1.jpg", "2026-09-01T10:00:00Z"),
      ("p2", "pets/IMG_2.jpg", "2026-09-02T10:00:00Z"),
      ("p3", "pets/IMG_3.jpg", "2026-09-03T10:00:00Z"),
    });
    foreach (var item in items)
    {
      library.AddAnimalFace(item, "cat", animals.Face("cat_a", 0.01));
    }

    library.Sweep(items);
    library.People.RunPending();
    Require(GroupCount(library.Queries.UnknownGroups(minDays: 2, 0, 20, 8, kind: "animal")) == 1, "Before undo, the animal faces form a recurring group.");

    UndoImport(library, "job_pets");
    library.People.RunPending();

    var after = library.Queries.UnknownGroups(minDays: 1, 0, 20, 8, kind: "animal");
    Require(GroupCount(after) == 0, "After undo, the animals' UnknownGroups is empty.");
    RequireNoBrokenFaces(library, after);
  }

  /// <summary>Test 3: import, learn, undo, import overlapping set, learn, undo again, import again.</summary>
  private static void FacesOfALaterImportDoNotJoinGroupsOfAnUndoneImport()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(103);

    var aItems = SeedImport(library, "job_a", new[]
    {
      ("a1", "a/IMG_1.jpg", "2026-09-01T10:00:00Z"),
      ("a2", "a/IMG_2.jpg", "2026-09-02T10:00:00Z"),
      ("a3", "a/IMG_3.jpg", "2026-09-03T10:00:00Z"),
      ("a4", "a/IMG_4.jpg", "2026-09-04T10:00:00Z"),
    });
    var aFaces = aItems.Select(item => library.AddFace(item, faces.Face("person_x", 0.01))).ToHashSet(StringComparer.Ordinal);
    library.Sweep(aItems);
    library.People.RunPending();
    Require(GroupCount(library.Queries.UnknownGroups(minDays: 2, 0, 20, 8)) == 1, "Import A produces 1 group.");

    UndoImport(library, "job_a");
    library.People.RunPending();
    Require(GroupCount(library.Queries.UnknownGroups(minDays: 1, 0, 20, 8)) == 0, "Undoing A clears all groups.");

    var bItems = SeedImport(library, "job_b", new[]
    {
      ("b1", "b/IMG_1.jpg", "2026-09-10T10:00:00Z"),
      ("b2", "b/IMG_2.jpg", "2026-09-11T10:00:00Z"),
      ("b3", "b/IMG_3.jpg", "2026-09-12T10:00:00Z"),
      ("b4", "b/IMG_4.jpg", "2026-09-13T10:00:00Z"),
      ("b5", "b/IMG_5.jpg", "2026-09-14T10:00:00Z"),
    });
    var bFaces = new HashSet<string>(StringComparer.Ordinal);
    for (var i = 0; i < 3; i++)
    {
      bFaces.Add(library.AddFace(bItems[i], faces.Face("person_x", 0.01)));
    }

    for (var i = 3; i < 5; i++)
    {
      bFaces.Add(library.AddFace(bItems[i], faces.Face("person_y", 0.01)));
    }

    library.Sweep(bItems);
    library.People.RunPending();
    var afterB = library.Queries.UnknownGroups(minDays: 2, 0, 20, 8);
    Require(GroupCount(afterB) == 2, $"Import B produces 2 groups; got {GroupCount(afterB)}.");
    RequireGroupsContainOnlyLiveFaces(library, afterB, aFaces);
    var countsAfterB = afterB["groups"]!.AsArray()
        .Select(g => (Photos: g!["items"]!.GetValue<int>(), Days: g["days"]!.GetValue<int>()))
        .OrderByDescending(c => c.Photos)
        .ToArray();
    Require(countsAfterB.SequenceEqual(new[] { (3, 3), (2, 2) }), $"Import B group counts must match only live photos: got {string.Join(", ", countsAfterB)}.");

    UndoImport(library, "job_b");
    library.People.RunPending();
    Require(GroupCount(library.Queries.UnknownGroups(minDays: 1, 0, 20, 8)) == 0, "Undoing B clears all groups.");

    var cItems = SeedImport(library, "job_c", new[]
    {
      ("c1", "c/IMG_1.jpg", "2026-09-20T10:00:00Z"),
      ("c2", "c/IMG_2.jpg", "2026-09-21T10:00:00Z"),
    });
    foreach (var item in cItems)
    {
      library.AddFace(item, faces.Face("person_x", 0.01));
    }

    library.Sweep(cItems);
    library.People.RunPending();
    var afterC = library.Queries.UnknownGroups(minDays: 2, 0, 20, 8);
    Require(GroupCount(afterC) == 1, "Import C produces 1 group.");
    RequireGroupsContainOnlyLiveFaces(library, afterC, aFaces.Concat(bFaces).ToHashSet(StringComparer.Ordinal));
    var groupC = afterC["groups"]!.AsArray()[0]!;
    Require(groupC["items"]!.GetValue<int>() == 2 && groupC["days"]!.GetValue<int>() == 2, $"Import C counts only its 2 live photos across 2 days; got {groupC}.");

    // A restart of PeopleService reproduces the exact same cards and counts (no restart needed).
    var reopened = library.Reopen();
    reopened.EnsureLoaded();
    reopened.RunPending();
    var afterRestart = library.Queries.UnknownGroups(minDays: 2, 0, 20, 8);
    Require(GroupCount(afterRestart) == 1, "Restart keeps the same group count.");
    var restartedGroup = afterRestart["groups"]!.AsArray()[0]!;
    Require(
        restartedGroup["groupId"]!.GetValue<string>() == groupC["groupId"]!.GetValue<string>()
          && restartedGroup["items"]!.GetValue<int>() == groupC["items"]!.GetValue<int>()
          && restartedGroup["days"]!.GetValue<int>() == groupC["days"]!.GetValue<int>(),
        $"Restart changes nothing on the page: before={groupC}, after={restartedGroup}.");
    RequireNoBrokenFaces(library, afterRestart);
  }

  /// <summary>Test 4: no group_face_id or twin_face_id names a face not in faces, and group_weak is null where group_face_id is null.</summary>
  private static void NoGroupFaceIdNamesAGoneFaceAfterAnUndo()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(104);

    var aItems = SeedImport(library, "job_a", new[]
    {
      ("a1", "a/IMG_1.jpg", "2026-09-01T10:00:00Z"),
      ("a2", "a/IMG_2.jpg", "2026-09-02T10:00:00Z"),
      ("a3", "a/IMG_3.jpg", "2026-09-03T10:00:00Z"),
    });
    foreach (var item in aItems)
    {
      library.AddFace(item, faces.Face("person_x", 0.01));
    }

    library.Sweep(aItems);
    library.People.RunPending();
    UndoImport(library, "job_a");
    library.People.RunPending();

    var bItems = SeedImport(library, "job_b", new[]
    {
      ("b1", "b/IMG_1.jpg", "2026-09-10T10:00:00Z"),
      ("b2", "b/IMG_2.jpg", "2026-09-11T10:00:00Z"),
      ("b3", "b/IMG_3.jpg", "2026-09-12T10:00:00Z"),
    });
    foreach (var item in bItems)
    {
      library.AddFace(item, faces.Face("person_x", 0.01));
    }

    library.Sweep(bItems);
    library.People.RunPending();

    // Also add an overlapping import C that stays when B is undone, so surviving faces rewrite their group_face_id.
    var cItems = SeedImport(library, "job_c", new[]
    {
      ("c1", "c/IMG_1.jpg", "2026-09-20T10:00:00Z"),
      ("c2", "c/IMG_2.jpg", "2026-09-21T10:00:00Z"),
    });
    foreach (var item in cItems)
    {
      library.AddFace(item, faces.Face("person_x", 0.01));
    }

    library.Sweep(cItems);
    library.People.RunPending();
    UndoImport(library, "job_b");
    library.People.RunPending();

    RequireNoDanglingFacePeopleReferences(library);
  }

  /// <summary>Test 5: the undo commits after FaceLibrary.Load and before the state is set. When the load ends, no group holds a removed face.</summary>
  private static void UndoWhileThePeopleStateLoadsLeavesNoGhosts()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(105);
    var items = SeedImport(library, "job_a", new[]
    {
      ("a1", "a/IMG_1.jpg", "2026-09-01T10:00:00Z"),
      ("a2", "a/IMG_2.jpg", "2026-09-02T10:00:00Z"),
      ("a3", "a/IMG_3.jpg", "2026-09-03T10:00:00Z"),
    });
    foreach (var item in items)
    {
      library.AddFace(item, faces.Face("person_a", 0.01));
    }

    library.Sweep(items);
    library.People.RunPending();

    // Reopen a cold PeopleService so FaceLibrary.Load runs fresh; commit the undo after Load+Learn and before current is set.
    var reopened = library.Reopen();
    var undoRan = false;
    reopened.LibraryLoaded = () =>
    {
      undoRan = true;
      UndoImport(library, "job_a", reopened);
    };

    reopened.EnsureLoaded();
    Require(undoRan, "The undo ran while EnsureLoaded was in progress.");
    reopened.RunPending();

    Require(GroupCount(library.Queries.UnknownGroups(minDays: 1, 0, 20, 8)) == 0, "No group holds a removed face after an undo during load.");
    RequireNoDanglingFacePeopleReferences(library);
  }

  /// <summary>Test 6: a LearnPass builds its state, the undo commits and its forget runs, then the pass swaps. After the following rebuild no group holds a removed face.</summary>
  private static void AnUndoDuringALearnPassIsFollowedByARebuild()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(106);
    var items = SeedImport(library, "job_a", new[]
    {
      ("a1", "a/IMG_1.jpg", "2026-09-01T10:00:00Z"),
      ("a2", "a/IMG_2.jpg", "2026-09-02T10:00:00Z"),
      ("a3", "a/IMG_3.jpg", "2026-09-03T10:00:00Z"),
    });
    foreach (var item in items)
    {
      library.AddFace(item, faces.Face("person_a", 0.01));
    }

    library.Sweep(items);
    library.People.RunPending();

    var hookRan = false;
    library.People.LearnPassBuilt = () =>
    {
      hookRan = true;
      UndoImport(library, "job_a");
      // Worker runs while learnGate is still held by LearnPass: it reconciles FaceLibrary and leaves rebuildPending set.
      library.People.RunPending();
    };

    var passWrites = library.People.LearnPass(CancellationToken.None);
    library.People.LearnPassBuilt = null;
    Require(hookRan, "Undo ran while LearnPass held learnGate.");
    library.People.Committed(passWrites, "sweep", passWrites.Count);

    // Worker's next turn runs the queued Rebuild after LearnPass released learnGate.
    library.People.RunPending();

    Require(GroupCount(library.Queries.UnknownGroups(minDays: 1, 0, 20, 8)) == 0, "The rebuild after LearnPass removes every ghost face.");
    RequireNoDanglingFacePeopleReferences(library);
  }

  /// <summary>Test 7: undo a running import whose face stage has not finished. No group holds a removed face, and people.changed names the removed ids.</summary>
  private static void CancelAndUndoWhileFacesAreFoundLeavesNoGhosts()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(107);
    var items = SeedImport(library, "job_running", new[]
    {
      ("r1", "run/IMG_1.jpg", "2026-09-01T10:00:00Z"),
      ("r2", "run/IMG_2.jpg", "2026-09-02T10:00:00Z"),
      ("r3", "run/IMG_3.jpg", "2026-09-03T10:00:00Z"),
    }, jobState: "running");
    // Only the first two photos had faces detected before Cancel and undo stopped the import.
    library.AddFace(items[0], faces.Face("person_r", 0.01));
    library.AddFace(items[1], faces.Face("person_r", 0.01));
    library.Sweep(items[0], items[1]);
    library.People.RunPending();
    Require(GroupCount(library.Queries.UnknownGroups(minDays: 2, 0, 20, 8)) == 1, "Detected faces show before Cancel and undo.");

    var notices = new List<PeopleChangeNotice>();
    library.People.Changed += notice => notices.Add(notice);

    UndoImport(library, "job_running");
    library.People.RunPending();

    Require(GroupCount(library.Queries.UnknownGroups(minDays: 1, 0, 20, 8)) == 0, "No group holds a removed face after cancelling a running import.");
    var noticedItems = notices.SelectMany(notice => notice.MinnexItemIds).ToHashSet(StringComparer.Ordinal);
    Require(items.All(noticedItems.Contains), $"people.changed must name all removed ids; got [{string.Join(", ", noticedItems)}].");
  }

  /// <summary>Test 8: undo an import whose files were also given to photos that stay. No group holds a face the undo deleted or marked lost.</summary>
  private static void AnUndoThatKeepsPhotosForgetsTheFacesTheyLost()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(108);

    // Import 1 owns the kept photo with face1 on its shown revision; Import 2 owns another copy merged into it with face2.
    var keepItems = SeedImport(library, "job_keep", new[]
    {
      ("a1", "keep/IMG_1.jpg", "2026-09-01T10:00:00Z"),
      ("a2", "keep/IMG_2.jpg", "2026-09-02T10:00:00Z"),
    });
    var extraItems = SeedImport(library, "job_extra", new[]
    {
      ("z1", "extra/IMG_1_copy.jpg", "2026-09-01T10:00:00Z"),
      ("z2", "extra/IMG_2_copy.jpg", "2026-09-02T10:00:00Z"),
    });
    // Mark job_extra's copies as seen later than job_keep's minnex items so undoing job_extra detaches them into GaveBack.
    library.Execute("UPDATE file_copies SET first_seen_at = '2026-09-15T10:00:00.000Z' WHERE id IN (SELECT file_copy_id FROM discovered_files WHERE job_id = 'job_extra');");

    // Merge extra copies into kept photos so undoing job_extra puts a1 and a2 in GaveBack (not Removed).
    var merges = new MinnexItemService(library.Path);
    Require(merges.Merge(keepItems[0], extraItems[0], "duplicate") == keepItems[0], "z1 merges into a1.");
    Require(merges.Merge(keepItems[1], extraItems[1], "duplicate") == keepItems[1], "z2 merges into a2.");

    var extraRev0 = library.Scalar<string>("SELECT r.id FROM file_copy_revisions AS r JOIN discovered_files AS d ON d.file_copy_id = r.file_copy_id WHERE d.job_id = 'job_extra' AND d.relative_path = 'extra/IMG_1_copy.jpg';");
    var extraRev1 = library.Scalar<string>("SELECT r.id FROM file_copy_revisions AS r JOIN discovered_files AS d ON d.file_copy_id = r.file_copy_id WHERE d.job_id = 'job_extra' AND d.relative_path = 'extra/IMG_2_copy.jpg';");

    var keepFace0 = library.AddFace(keepItems[0], faces.Face("person_keep", 0.01));
    var keepFace1 = library.AddFace(keepItems[1], faces.Face("person_keep", 0.01));
    // Add detected faces of a second person on the extra revisions (not the shown revision).
    var extraFace0 = library.AddFace(keepItems[0], faces.Face("person_extra", 0.01), x: 0.2, y: 0.3, revisionId: extraRev0);
    var extraFace1 = library.AddFace(keepItems[1], faces.Face("person_extra", 0.01), x: 0.2, y: 0.3, revisionId: extraRev1);
    // Give extraFace1 a kept-apart pair or answer? No, leave extraFace0 unreferenced (deleted via undo_faces) and
    // give extraFace1 a rejection so undo_kept_faces marks it 'lost'.
    var dummyPerson = library.Person("Someone Else");
    library.Run("faces.takeAway", new { personId = dummyPerson }, new[] { extraFace1 });

    library.Sweep(keepItems);
    library.People.RunPending();
    Require(library.People.LibraryHasFace(extraFace0) && library.People.LibraryHasFace(extraFace1), "Both extra-copy faces are in FaceLibrary before undo.");

    var undone = UndoImport(library, "job_extra");
    Require(undone.Removed.Count == 0 && undone.GaveBack.Count == 2, $"Undoing job_extra keeps both photos in GaveBack; got removed={undone.Removed.Count}, gaveBack={undone.GaveBack.Count}.");
    library.People.RunPending();

    Require(!library.People.LibraryHasFace(extraFace0), "The face deleted from the kept photo leaves FaceLibrary.");
    Require(!library.People.LibraryHasFace(extraFace1), "The face marked lost on the kept photo leaves FaceLibrary.");
    Require(library.People.LibraryHasFace(keepFace0) && library.People.LibraryHasFace(keepFace1), "The kept photo's own faces remain.");
    var groups = library.Queries.UnknownGroups(minDays: 1, 0, 20, 8);
    RequireGroupsContainOnlyLiveFaces(library, groups, new HashSet<string>(StringComparer.Ordinal) { extraFace0, extraFace1 });
    Require(GroupCount(groups) == 1, $"Only the kept person's group stays; got {GroupCount(groups)}.");
  }

  /// <summary>Test 9: a person named only on faces of the import. After undo, Everyone, count, portrait and Is this...? show no removed face.</summary>
  private static void AnUndoTakesANamedPersonsFacesOut()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(109);
    var items = SeedImport(library, "job_named", new[]
    {
      ("n1", "named/IMG_1.jpg", "2026-09-01T10:00:00Z"),
      ("n2", "named/IMG_2.jpg", "2026-09-02T10:00:00Z"),
      ("n3", "named/IMG_3.jpg", "2026-09-03T10:00:00Z"),
    });
    var face0 = library.AddFace(items[0], faces.Face("anna", 0.01));
    var face1 = library.AddFace(items[1], faces.Face("anna", 0.01));
    var face2 = library.AddFace(items[2], faces.Face("anna", 0.01));
    var removedFaces = new HashSet<string>(StringComparer.Ordinal) { face0, face1, face2 };

    library.Sweep(items);
    var anna = library.Person("Anna");
    // Assign face0 as Anna and clear has_user_intent (as when Anna's name came from file metadata or all photos of the
    // import are taken out), so undoing job_named removes all three photos of Anna.
    library.Run("faces.assign", new { personId = anna, twins = false }, new[] { face0 });
    library.Run("people.update", new { coverFaceId = face0 }, new[] { anna }, surface: "people_page");
    library.Execute("UPDATE minnex_items SET has_user_intent = 0 WHERE id = $id;", ("$id", items[0]));
    library.People.RunPending();

    var beforeGet = library.Queries.Get(anna)!;
    Require(beforeGet["photoCount"]!.GetValue<int>() >= 1, "Before undo, Anna has at least one photo.");

    var undone = UndoImport(library, "job_named");
    Require(undone.Removed.Count == 3, $"All three photos of job_named are removed; got {undone.Removed.Count}.");
    library.People.RunPending();

    var everyone = library.Queries.List(null, false, false, 0, 50);
    foreach (var card in everyone["people"]!.AsArray())
    {
      if (card!["id"]!.GetValue<string>() == anna)
      {
        Require(card["photoCount"]!.GetValue<int>() == 0, $"Anna must have 0 photos in Everyone after undo; got {card}.");
        var portrait = card["portrait"]?["faceId"]?.GetValue<string>() ?? card["portraitFaceId"]?.GetValue<string>();
        Require(portrait is null || !removedFaces.Contains(portrait), $"Everyone portrait must not name a removed face: {card}.");
      }
    }

    var afterGet = library.Queries.Get(anna);
    if (afterGet is not null)
    {
      Require(afterGet["photoCount"]!.GetValue<int>() == 0, $"Anna's photoCount must be 0 after undo; got {afterGet}.");
      var portraitFaceId = afterGet["portrait"]?["faceId"]?.GetValue<string>() ?? afterGet["portraitFaceId"]?.GetValue<string>();
      Require(portraitFaceId is null || !removedFaces.Contains(portraitFaceId), $"Anna's portrait must not name a removed face: {afterGet}.");
    }

    var suggestions = library.Queries.Suggestions(anna);
    if (suggestions is not null)
    {
      var tiles = suggestions["tiles"]?.AsArray() ?? new JsonArray();
      Require(tiles.Count == 0, $"Anna's suggestions must be empty after undo; got {suggestions}.");
    }

    var suggested = PeopleSuggestionQueries.Of(library.Path, library.People, library.Queries).Suggested(0, 50, 8, null);
    var suggestedFaces = (suggested["people"]?.AsArray() ?? new JsonArray())
        .SelectMany(p => (p?["tiles"]?.AsArray() ?? p?["faces"]?.AsArray() ?? new JsonArray()).Select(f => f?["faceId"]?.GetValue<string>()))
        .OfType<string>()
        .ToArray();
    Require(suggestedFaces.All(id => !removedFaces.Contains(id)), $"Is this...? must show no removed face; got {string.Join(", ", suggestedFaces)}.");
  }

  /// <summary>Test 10: the removed faces have no face_people row yet. The forget still raises people.changed with the removed ids.</summary>
  private static void AnUndoRaisesPeopleChangedWithoutWrites()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(110);
    var items = SeedImport(library, "job_single", new[] { ("s1", "single/IMG_1.jpg", "2026-09-01T10:00:00Z") });
    library.AddFace(items[0], faces.Face("solo", 0.01));

    // Load into FaceLibrary and settle any initial baseline writes; a single ungrouped face writes 0 face_people rows.
    library.People.EnsureLoaded();
    library.People.RunPending();
    Require(library.Scalar<long>("SELECT COUNT(*) FROM face_people;") == 0, "The single face has no face_people row.");

    var notices = new List<PeopleChangeNotice>();
    library.People.Changed += notice => notices.Add(notice);

    UndoImport(library, "job_single");
    library.People.RunPending();

    Require(notices.Count >= 1, "Forget must raise people.changed even when the rebuild has 0 writes.");
    var noticedItems = notices.SelectMany(notice => notice.MinnexItemIds).ToHashSet(StringComparer.Ordinal);
    Require(noticedItems.Contains(items[0]), $"people.changed must include the removed item id '{items[0]}'; got [{string.Join(", ", noticedItems)}].");
  }

  /// <summary>Test 11: one undo starts exactly one full learn.</summary>
  private static void AnUndoRunsOneLearnOfTheLibrary()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(111);
    var keep = SeedImport(library, "job_keep", new[]
    {
      ("k1", "keep/IMG_1.jpg", "2026-09-01T10:00:00Z"),
      ("k2", "keep/IMG_2.jpg", "2026-09-02T10:00:00Z"),
    });
    var gone = SeedImport(library, "job_gone", new[]
    {
      ("g1", "gone/IMG_1.jpg", "2026-09-03T10:00:00Z"),
      ("g2", "gone/IMG_2.jpg", "2026-09-04T10:00:00Z"),
    });
    foreach (var item in keep)
    {
      library.AddFace(item, faces.Face("keep_person", 0.01));
    }

    foreach (var item in gone)
    {
      library.AddFace(item, faces.Face("gone_person", 0.01));
    }

    library.Sweep(keep.Concat(gone).ToArray());
    library.People.RunPending();

    var importUndoneStages = IntentDerivationRoutes.For(EngineDerivationRequests.ImportUndone)!.StageIds;
    Require(!importUndoneStages.Contains(FaceStageContracts.LearnPeopleStageId), "import_undone must not include LearnPeople because ForgetRemoved runs the single learn.");

    var learnsBefore = library.People.LearnCount;
    UndoImport(library, "job_gone");
    library.People.RunPending();
    var learnsAfter = library.People.LearnCount;
    Require(learnsAfter - learnsBefore == 1, $"One undo must run exactly one full learn; ran {learnsAfter - learnsBefore}.");
  }

  /// <summary>Test 12: open a library whose group_face_id names a missing face. After the first learn no row names a missing face.</summary>
  private static void ALibraryWithGroupIdsOfGoneFacesIsPutRightByItsFirstLearn()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(112);
    var i1 = library.AddItem("a1", "2026-09-01T10:00:00Z");
    var i2 = library.AddItem("a2", "2026-09-02T10:00:00Z");
    var i3 = library.AddItem("b1", "2026-09-03T10:00:00Z");
    var f1 = library.AddFace(i1, faces.Face("p1", 0.01));
    var f2 = library.AddFace(i2, faces.Face("p1", 0.01));
    var f3 = library.AddFace(i3, faces.Face("p2", 0.01));
    library.Sweep(i1, i2, i3);
    library.People.RunPending();

    // Corrupt stored face_people rows so both a grouped face and an ungrouped face name missing group/twin faces.
    library.Execute("UPDATE face_people SET group_face_id = 'face_missing_0001', group_weak = 1, twin_face_id = 'face_missing_0002' WHERE face_id = $f1;", ("$f1", f1));
    library.Execute(
        """
        INSERT INTO face_people (face_id, group_face_id, group_weak, twin_face_id, updated_at)
        VALUES ($f3, 'face_missing_0003', 1, 'face_missing_0004', '2026-10-01T00:00:00Z')
        ON CONFLICT (face_id) DO UPDATE SET group_face_id = excluded.group_face_id, group_weak = excluded.group_weak, twin_face_id = excluded.twin_face_id;
        """,
        ("$f3", f3));
    Require(library.Scalar<long>("SELECT COUNT(*) FROM face_people WHERE group_face_id NOT IN (SELECT id FROM faces);") == 2, "Precondition: 2 rows hold missing group_face_id.");

    var reopened = library.Reopen();
    reopened.EnsureLoaded();
    reopened.RunPending();

    RequireNoDanglingFacePeopleReferences(library);
    Require(library.Scalar<string?>("SELECT group_face_id FROM face_people WHERE face_id = $f1;", ("$f1", f1)) is string liveGroup && (liveGroup == f1 || liveGroup == f2), "The live grouped face now names a live face.");
  }

  /// <summary>Test 13: FaceLibrary.Load does not run again, and rows of other photos keep their row numbers.</summary>
  private static void ForgettingRemovedPhotosReadsOnlyTheirFaces()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(113);
    var keep = SeedImport(library, "job_keep", new[]
    {
      ("k1", "keep/IMG_1.jpg", "2026-09-01T10:00:00Z"),
      ("k2", "keep/IMG_2.jpg", "2026-09-02T10:00:00Z"),
    });
    var gone = SeedImport(library, "job_gone", new[]
    {
      ("g1", "gone/IMG_1.jpg", "2026-09-03T10:00:00Z"),
      ("g2", "gone/IMG_2.jpg", "2026-09-04T10:00:00Z"),
    });
    var keepFace0 = library.AddFace(keep[0], faces.Face("keep", 0.01));
    var keepFace1 = library.AddFace(keep[1], faces.Face("keep", 0.01));
    var goneFace0 = library.AddFace(gone[0], faces.Face("gone", 0.01));
    var goneFace1 = library.AddFace(gone[1], faces.Face("gone", 0.01));

    library.Sweep(keep.Concat(gone).ToArray());
    library.People.RunPending();

    var loadsBefore = library.People.LibraryLoadCount;
    var keepRow0Before = library.People.LibraryRowOf(keepFace0);
    var keepRow1Before = library.People.LibraryRowOf(keepFace1);
    Require(keepRow0Before is not null && keepRow1Before is not null, "Kept faces have row numbers before undo.");

    UndoImport(library, "job_gone");
    library.People.RunPending();

    Require(library.People.LibraryLoadCount == loadsBefore, $"FaceLibrary.Load must not run again; loads before={loadsBefore}, after={library.People.LibraryLoadCount}.");
    Require(library.People.LibraryRowOf(keepFace0) == keepRow0Before && library.People.LibraryRowOf(keepFace1) == keepRow1Before, "Kept faces keep their exact row numbers in FaceLibrary.");
    Require(library.People.LibraryRowOf(goneFace0) is null && library.People.LibraryRowOf(goneFace1) is null, "Removed faces are gone from FaceLibrary.");
  }

  /// <summary>Test 14: a merge of photos with only pet faces takes the lost faces out of memory.</summary>
  private static void AMergeOfPhotosWithOnlyPetFacesTakesTheLostFacesOutOfMemory()
  {
    using var library = new FaceTestLibrary();
    var animals = new SyntheticFaces(114, dimensions: PetSchema.EmbeddingValues);
    var p1 = library.AddItem("cat1", "2026-09-01T10:00:00Z");
    var p2 = library.AddItem("cat2", "2026-09-02T10:00:00Z");
    var shownPetFace = library.AddAnimalFace(p1, "cat", animals.Face("whiskers", 0.01), x: 0.5, y: 0.5, w: 0.4, h: 0.4);
    var copyPetFace = library.AddAnimalFace(p2, "cat", animals.Face("whiskers", 0.01), x: 0.5, y: 0.5, w: 0.4, h: 0.4);
    // Record that human face detection ran on p1 and found no human faces (only pets), as the pipeline does.
    library.Execute(
        """
        INSERT INTO face_detections (minnex_item_id, revision_id, state, face_count, detector_model, embedding_model, detected_at)
        SELECT id, shown_revision_id, 'no_faces', 0, $detector, $embedding, '2026-09-29T10:00:00.000Z'
        FROM minnex_items WHERE id = $p1;
        """,
        ("$detector", DetectFacesStageExecutor.DetectorModelId),
        ("$embedding", DetectFacesStageExecutor.EmbeddingModelId),
        ("$p1", p1));
    library.Sweep(p1, p2);
    library.People.RunPending();
    Require(library.People.LibraryHasFace(shownPetFace) && library.People.LibraryHasFace(copyPetFace), "Both pet faces are loaded before merge.");
    Require(GroupCount(library.Queries.UnknownGroups(minDays: 2, 0, 20, 8, kind: "animal")) == 1, "Before merge, the two photos form an animal group.");

    // Merge p2 into p1 (duplicate detection merge) and fold faces just as DetectDuplicatesStageExecutor does.
    var merges = new MinnexItemService(library.Path);
    Require(merges.Merge(p1, p2, "duplicate") == p1, "p2 merges into p1.");
    IReadOnlyList<string> faced;
    using (var connection = library.Open())
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      var lost = library.Intent.FoldCopyFaces(connection, transaction, new[] { p1 });
      Require(lost == 1, $"Folding the merged pet copy must mark 1 pet face lost; got {lost}.");
      faced = CopyStageSupport.WithFaces(command, new[] { p1 });
      transaction.Commit();
    }

    Require(faced.SequenceEqual(new[] { p1 }), $"CopyStageSupport.WithFaces must include a survivor with only animal faces; got [{string.Join(", ", faced)}].");
    Require(library.Scalar<string>("SELECT state FROM faces WHERE id = $id;", ("$id", copyPetFace)) == "lost", "Copy pet face is marked lost.");

    // Run the FoldedFaces relearn (MatchFaces + LearnPeople) for the survivor.
    library.Sweep(faced.ToArray());
    library.People.RunPending();

    Require(!library.People.LibraryHasFace(copyPetFace), "The lost pet face is no longer in FaceLibrary.");
    Require(library.People.LibraryHasFace(shownPetFace), "The surviving shown pet face remains in FaceLibrary.");
    var animalGroups = library.Queries.UnknownGroups(minDays: 1, 0, 20, 8, kind: "animal");
    RequireGroupsContainOnlyLiveFaces(library, animalGroups, new HashSet<string>(StringComparer.Ordinal) { copyPetFace });
  }

  /// <summary>Test 15: run GoneMinnexItemRows.Clean with a face under a merged-away id. No group lists the deleted face.</summary>
  private static void TheStartCleaningOfGoneRowsTellsTheLoadedPeopleState()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(115);
    var p1 = library.AddItem("p1", "2026-09-01T10:00:00Z");
    var p2 = library.AddItem("p2", "2026-09-02T10:00:00Z");
    var p3 = library.AddItem("p3", "2026-09-03T10:00:00Z");
    var rev2 = library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", p2));
    var f3 = library.AddFace(p3, faces.Face("ghost_clean", 0.01));

    // Merge p2 into p1 first, then insert a stale face under the merged-away id p2 (as a late pre-guard write left behind).
    var merges = new MinnexItemService(library.Path);
    Require(merges.Merge(p1, p2, "duplicate") == p1, "p2 merges into p1.");
    var f2 = library.AddFace(p2, faces.Face("ghost_clean", 0.01), revisionId: rev2);

    // Load PeopleService so FaceLibrary holds f2 (resolved to survivor p1) and groups f2 with f3.
    library.People.EnsureLoaded();
    library.People.RunPending();
    Require(library.People.LibraryHasFace(f2), "f2 is loaded in FaceLibrary before Clean.");
    Require(GroupCount(library.Queries.UnknownGroups(minDays: 2, 0, 20, 8)) == 1, "Before Clean, f2 and f3 form a group.");

    var derivations = new EngineDerivationRequests(library.Path);
    GoneMinnexItemRows.Clean(library.Path, derivations, people: library.People);
    library.People.RunPending();

    Require(library.Scalar<long>("SELECT COUNT(*) FROM faces WHERE id = $id;", ("$id", f2)) == 0, "Clean deletes the stale face under the merged-away id.");
    Require(!library.People.LibraryHasFace(f2), "Clean tells the loaded PeopleService to forget the deleted face.");
    var groups = library.Queries.UnknownGroups(minDays: 1, 0, 20, 8);
    RequireGroupsContainOnlyLiveFaces(library, groups, new HashSet<string>(StringComparer.Ordinal) { f2 });
  }

  /// <summary>Test 16: a merge between claim and commit makes AfterStageCommit delete faces. No group lists them.</summary>
  private static void TheGuardAfterAStageCommitTellsTheLoadedPeopleState()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(116);
    var p1 = library.AddItem("p1", "2026-09-01T10:00:00Z");
    var p2 = library.AddItem("p2", "2026-09-02T10:00:00Z");
    var p3 = library.AddItem("p3", "2026-09-03T10:00:00Z");
    var rev2 = library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", p2));
    var f3 = library.AddFace(p3, faces.Face("ghost_guard", 0.01));
    library.Sweep(p1, p3);
    library.People.RunPending();

    // Run a single-item stage through PipelineSchedulerService wired with onGoneItemsForgotten: library.People.ForgetRemoved.
    // Between claim and commit, p2 merges into p1; the stage writes a face under p2 and loads it into PeopleService,
    // then AfterStageCommit deletes it and calls onGoneItemsForgotten after commit.
    var merges = new MinnexItemService(library.Path);
    var ghostEmbedding = faces.Face("ghost_guard", 0.01);
    string? lateFaceId = null;
    var stageId = new StageId("test_face_guard_stage");
    var stageContract = new StageContract(
        stageId,
        Array.Empty<FieldName>(),
        new[] { new FieldName("guard_done") },
        Array.Empty<FieldName>(),
        Array.Empty<FieldName>(),
        PipelineExecutionClass.StreamingItemWorker,
        null,
        "guard test stage",
        "Guard test stage.",
        StageCategory.Core,
        EstimatedCostPerItem: 1,
        Retryable: true,
        Idempotent: true);
    var executor = new MergeDuringStageExecutor(
        stageId,
        onBeforeCommit: () =>
        {
          Require(merges.Merge(p1, p2, "duplicate") == p1, "p2 merges into p1 between claim and commit.");
          // Simulate a face written under the merged-away id p2 that was also matched into FaceLibrary before the guard cleaned it.
          lateFaceId = library.AddFace(p2, ghostEmbedding, revisionId: rev2);
          library.People.Match(new[] { p1 });
          library.People.RunPending();
          Require(library.People.LibraryHasFace(lateFaceId), "The late face under p2 is in FaceLibrary before AfterStageCommit.");
        });
    var stageRegistry = new InMemoryStageRegistry(new[] { stageContract });
    var executorRegistry = new StageExecutorRegistry(new IPipelineStageExecutor[] { executor });
    var jobCreation = new PipelineJobCreationService(library.Path, stageRegistry, jobIdFactory: () => "job_guard_people");
    var created = jobCreation.Create(new PipelineJobCreationRequest(
        PipelineJobType.Enrichment,
        "job_guard_people",
        new[] { stageId },
        ParallelismConfig: new PipelineParallelismConfig(SubtaskSlots: 1, ConvergenceBudget: 1),
        SeedItems: new[] { new PipelineSeedItem(MinnexItemId: p2) }));

    var scheduler = new PipelineSchedulerService(
        library.Path,
        new PipelineSchedulerOptions(1, TickInterval: TimeSpan.FromMilliseconds(10)),
        executorRegistry: executorRegistry,
        onGoneItemsForgotten: library.People.ForgetRemoved);
    scheduler.Start();
    try
    {
      var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
      while (library.Scalar<string>("SELECT state FROM jobs WHERE id = $id;", ("$id", created.JobId)) is not ("completed" or "completed_with_errors" or "failed" or "cancelled"))
      {
        Require(DateTimeOffset.UtcNow < deadline, "Guard stage job must finish.");
        Thread.Sleep(20);
      }
    }
    finally
    {
      scheduler.StopAsync().GetAwaiter().GetResult();
    }

    library.People.RunPending();

    Require(lateFaceId is not null, "The late face was written during the stage.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM faces WHERE id = $id;", ("$id", lateFaceId)) == 0, "AfterStageCommit deleted the late face under the merged-away id.");
    Require(!library.People.LibraryHasFace(lateFaceId!), "AfterStageCommit told PeopleService to forget the late face after commit.");
    var groups = library.Queries.UnknownGroups(minDays: 1, 0, 20, 8);
    RequireGroupsContainOnlyLiveFaces(library, groups, new HashSet<string>(StringComparer.Ordinal) { lateFaceId! });
  }

  /// <summary>Test 17: second guard — a row of a non-active minnex item is in no group, suggestion or count; a row under a retired merge alias stays.</summary>
  private static void PeopleStateLeavesOutFacesOfMinnexItemsThatAreGone()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(117);
    var a1 = library.AddItem("a1", "2026-09-01T10:00:00Z");
    var a2 = library.AddItem("a2", "2026-09-02T10:00:00Z");
    var b1 = library.AddItem("b1", "2026-09-10T10:00:00Z");
    var b2 = library.AddItem("b2", "2026-09-11T10:00:00Z");
    var b3 = library.AddItem("b3", "2026-09-12T10:00:00Z");
    var fa1 = library.AddFace(a1, faces.Face("gone_person", 0.01));
    var fa2 = library.AddFace(a2, faces.Face("gone_person", 0.01));
    var fb2 = library.AddFace(b2, faces.Face("kept_person", 0.01));
    var fb3 = library.AddFace(b3, faces.Face("kept_person", 0.01));

    library.Sweep(a1, a2, b1, b2, b3);
    library.People.RunPending();
    Require(GroupCount(library.Queries.UnknownGroups(minDays: 2, 0, 20, 8)) == 2, "Both groups exist before direct DB mutation.");

    // Directly mark a1 deleted and remove a2 from minnex_items WITHOUT calling ForgetRemoved (stale FaceLibrary!).
    // Also merge b2 into b1 so b2 is a retired alias pointing to active b1 while FaceLibrary still stores fb2 under b2.
    library.Execute("UPDATE minnex_items SET state = 'deleted' WHERE id = $id;", ("$id", a1));
    library.Execute("PRAGMA foreign_keys = OFF; DELETE FROM minnex_items WHERE id = $id; PRAGMA foreign_keys = ON;", ("$id", a2));
    var merges = new MinnexItemService(library.Path);
    Require(merges.Merge(b1, b2, "duplicate") == b1, "b2 merges into b1.");

    // Rebuild PeopleGeneration from the still-stale FaceLibrary (no Reconcile / no ForgetRemoved).
    var writes = library.People.LearnPass(CancellationToken.None);
    library.People.Committed(writes, "sweep", writes.Count);
    library.People.RunPending();

    var groups = library.Queries.UnknownGroups(minDays: 1, 0, 20, 8);
    Require(GroupCount(groups) == 1, $"Only the active person's group stays; got {GroupCount(groups)}.");
    var goneFaces = new HashSet<string>(StringComparer.Ordinal) { fa1, fa2 };
    RequireGroupsContainOnlyLiveFaces(library, groups, goneFaces);
    // Verify fb2 (under retired alias b2 -> b1) stayed in its group!
    var groupId = groups["groups"]!.AsArray()[0]!["groupId"]!.GetValue<string>();
    var groupFaces = library.Queries.UnknownGroup(groupId, 0, 20)!["tiles"]!.AsArray()
        .Select(f => f!["faceId"]!.GetValue<string>())
        .ToHashSet(StringComparer.Ordinal);
    Require(groupFaces.Contains(fb2) && groupFaces.Contains(fb3), $"A face under a retired merge alias must stay in its group; got [{string.Join(", ", groupFaces)}].");
    Require(!groupFaces.Contains(fa1) && !groupFaces.Contains(fa2), "Faces of non-active minnex items must not appear.");
  }

  private static string[] SeedImport(FaceTestLibrary library, string jobId, (string Key, string RelativePath, string CapturedAt)[] files, string jobState = "completed")
  {
    LibraryTestRecords.SeedFiles(library.Path, jobId, library.SourceRoot, files.Select(f => (f.Key, f.RelativePath, 42_000L)).ToArray());
    library.Execute("UPDATE jobs SET state = $state WHERE id = $job;", ("$state", jobState), ("$job", jobId));
    var ids = new string[files.Length];
    for (var i = 0; i < files.Length; i++)
    {
      var itemId = $"{MinnexItems.IdPrefix}{files[i].Key}";
      ids[i] = itemId;
      library.Execute(
          "UPDATE minnex_items SET captured_at = $at, captured_at_precision = 'datetime', aspect_ratio = 1.5 WHERE id = $id;",
          ("$at", files[i].CapturedAt),
          ("$id", itemId));
    }

    return ids;
  }

  private static (ImportUndoPlan Plan, IReadOnlyList<string> Removed, IReadOnlyList<string> RemainingNeighbours, IReadOnlyList<string> Relink, IReadOnlyList<string> ThumbnailFiles, IReadOnlyList<string> GaveBack, IReadOnlyList<string> UndoItemIds) UndoImport(FaceTestLibrary library, string jobId, PeopleService? people = null)
  {
    var result = ImportUndo.Undo(library.Path, jobId, () => BaseTime, new EngineDerivationRequests(library.Path), people: people ?? library.People);
    Require(result is not null, $"Import '{jobId}' must be found and undone.");
    return result!.Value;
  }

  private static int GroupCount(JsonObject unknownGroups) => unknownGroups["groups"]!.AsArray().Count;

  private static JsonObject Naming(FaceTestLibrary library) => library.Queries.List(null, false, false, 0, 10)["naming"]!.AsObject();

  private static void RequireNoBrokenFaces(FaceTestLibrary library, JsonObject unknownGroups)
  {
    using var connection = library.Open();
    foreach (var group in unknownGroups["groups"]!.AsArray())
    {
      var groupId = group!["groupId"]!.GetValue<string>();
      var groupSource = PeopleEndpoints.ReadCropSource(connection, groupId, string.Empty);
      Require(groupSource.Refusal != "face_not_found", $"Group id '{groupId}' must not answer face_not_found.");
      foreach (var face in group["tiles"]!.AsArray())
      {
        var faceId = face!["faceId"]!.GetValue<string>();
        var source = PeopleEndpoints.ReadCropSource(connection, faceId, string.Empty);
        Require(source.Refusal != "face_not_found", $"Listed face '{faceId}' must not answer face_not_found.");
      }
    }
  }

  private static void RequireGroupsContainOnlyLiveFaces(FaceTestLibrary library, JsonObject unknownGroups, IReadOnlySet<string> forbiddenFaceIds)
  {
    RequireNoBrokenFaces(library, unknownGroups);
    foreach (var group in unknownGroups["groups"]!.AsArray())
    {
      var groupId = group!["groupId"]!.GetValue<string>();
      Require(!forbiddenFaceIds.Contains(groupId), $"Group id '{groupId}' must not name a removed/lost face.");
      foreach (var face in group["tiles"]!.AsArray())
      {
        var faceId = face!["faceId"]!.GetValue<string>();
        Require(!forbiddenFaceIds.Contains(faceId), $"Card face '{faceId}' must not name a removed/lost face.");
      }
    }
  }

  private static void RequireNoDanglingFacePeopleReferences(FaceTestLibrary library)
  {
    Require(
        library.Scalar<long>("SELECT COUNT(*) FROM face_people WHERE group_face_id IS NOT NULL AND group_face_id NOT IN (SELECT id FROM faces WHERE state = 'current');") == 0,
        "No face_people.group_face_id may name a missing or non-current face.");
    Require(
        library.Scalar<long>("SELECT COUNT(*) FROM face_people WHERE twin_face_id IS NOT NULL AND twin_face_id NOT IN (SELECT id FROM faces WHERE state = 'current');") == 0,
        "No face_people.twin_face_id may name a missing or non-current face.");
    Require(
        library.Scalar<long>("SELECT COUNT(*) FROM face_people WHERE group_face_id IS NULL AND group_weak IS NOT NULL;") == 0,
        "group_weak must be null wherever group_face_id is null.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  /// <summary>A single-item test stage whose lane triggers a merge between claim and commit so AfterStageCommit forgets the gone id.</summary>
  private sealed class MergeDuringStageExecutor : IBatchStageExecutor
  {
    private readonly Action onBeforeCommit;

    public MergeDuringStageExecutor(StageId stageId, Action onBeforeCommit)
    {
      StageId = stageId;
      this.onBeforeCommit = onBeforeCommit;
    }

    public StageId StageId { get; }

    public StageLaneProfile LaneProfile { get; } = new(1, 1);

    public IStageLane OpenLane(StageLaneContext context) => new Lane(onBeforeCommit);

    private sealed class Lane : IStageLane
    {
      private readonly Action onBeforeCommit;

      public Lane(Action onBeforeCommit) => this.onBeforeCommit = onBeforeCommit;

      public StageBatchCommit ExecuteBatch(IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken)
      {
        onBeforeCommit();
        return _ => items.Select(item => new StageItemResult(item.ItemId, new StageExecutionResult(Success: true, MinnexItemId: item.MinnexItemId))).ToArray();
      }

      public void Dispose()
      {
      }
    }
  }
}
