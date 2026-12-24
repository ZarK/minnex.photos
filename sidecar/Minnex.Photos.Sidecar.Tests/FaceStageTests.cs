using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.People;
using Microsoft.Data.Sqlite;

/// <summary>
/// Faces and people as stages, commands and queries: face answers through the intent service,
/// the match and learn sweeps over the library's faces, answers learned at once, the people
/// queries, the person facet source and the face evidence.
/// </summary>
internal static class FaceStageTests
{
  public static void Run()
  {
    FaceCommandsAnswerFacesWithHistoryAndUndo();
    AnswersOnATileCoverItsTwins();
    ConfirmingHundredsOfFacesIsOneQuickWrite();
    KeepsChosenFacesApartFromTheRest();
    TakingAFaceAwayFromItsOwnerLeavesNobody();
    NamingAGroupAnswersItsFacesAtThatMoment();
    MergingPersonsMovesTheirFaceAnswers();
    DrawnFacesAreFacesTheUserMade();
    HidingAPersonIsLoggedAndUndone();
    MatchKeepsNearestFacesAndOpensWithThem();
    MatchFollowsFacesThatArriveAndLeave();
    LearningSuggestsGroupsAndCountsPeople();
    ALearnPassWritesItsShareAndTheRestFollows();
    ALearnPassCommittedAfterAnAnswerIsWrittenOver();
    AnswersAreLearnedAtOnceAndGroupsFollowAPause();
    AutomaticNamesFollowTheSwitch();
    UndoingAMergeTakesBackTheNamesItMade();
    UndoingAMergeGivesBothPersonsTheirNamesBack();
    EvidenceGuardsPortraitsAndRemovals();
    PersonFacetSourceGivesPeopleAndNobody();
    HiddenPeopleStayOutOfNaming();
    HiddenPeopleAndPhotosOutOfSightFeedNoPeopleSurface();
    RelationsThatDoNotFitAreShownAndTheTreeLeavesOutTheLikeliestMistake();
    ViewsCarriedOverAfterAnswersEqualViewsWorkedOutAgain();
    ViewsFollowSightAsViewsWorkedOutAgain();
    PeopleQueryTests.Run();
    Console.WriteLine("Face stage tests passed.");
  }

  public static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private static void FaceCommandsAnswerFacesWithHistoryAndUndo()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(1);
    var item = library.AddItem("a", "2020-05-01T10:00:00");
    var face = library.AddFace(item, faces.Face("anna"));
    var other = library.AddFace(item, faces.Face("ben"), x: 0.2);
    var anna = library.Person("Anna Berg");

    library.Fails("faces.assign", new { personId = anna }, new[] { "face_unknown" }, "targets[0]");
    library.Fails("faces.assign", new { personId = "person_unknown" }, new[] { face }, "payload.personId");
    library.Fails("faces.assign", new { personId = anna, color = "x" }, new[] { face }, "payload.color");

    var assign = library.Run("faces.assign", new { personId = anna }, new[] { face });
    Require(library.Scalar<string>("SELECT answer || '|' || person_id FROM face_answers WHERE face_id = $id;", ("$id", face)) == $"person|{anna}", "An answer names the person.");
    Require(assign.AffectedMinnexItemIds.SequenceEqual(new[] { item }), "A face answer records the minnex item the face is in.");
    Require(assign.Derivations.Contains("face_owners") && assign.Derivations.Contains("unknown_groups"), "A face answer queues the face derivations.");
    var history = library.Intent.MinnexItemHistory(item, 0, 20);
    Require(history.Entries.Any(entry => entry.Text == "A face named Anna Berg"), "The photo's history shows the answer.");

    library.Run("faces.markNotFace", null, new[] { other });
    library.Run("faces.markStranger", null, new[] { other });
    Require(library.Scalar<string>("SELECT answer FROM face_answers WHERE face_id = $id;", ("$id", other)) == "set_aside", "A later answer replaces the earlier one.");
    library.Run("faces.markKnown", null, new[] { other });
    Require(library.Scalar<string>("SELECT coalesce(answer, 'none') || '|' || ask_again FROM face_answers WHERE face_id = $id;", ("$id", other)) == "none|1", "Asking again clears the set-aside answer and asks about the face again.");

    library.Fails("faces.keepApart", null, new[] { face }, "targets");
    library.Run("faces.keepApart", null, new[] { other, face });
    var (low, high) = string.CompareOrdinal(face, other) < 0 ? (face, other) : (other, face);
    Require(library.Rows("SELECT face_a_id || '|' || face_b_id FROM face_pairs_apart;").SequenceEqual(new[] { $"{low}|{high}" }), "A kept-apart pair is stored once, the smaller face id first.");

    var undo = library.Run("undo", new { changeSetId = assign.ChangeSetId });
    Require(undo.Revert!.Reverted == 1 && library.Scalar<long>("SELECT COUNT(*) FROM face_answers WHERE face_id = $id;", ("$id", face)) == 0, "Undo takes the answer back.");
  }

  private static void KeepsChosenFacesApartFromTheRest()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(4);
    var ids = Enumerable.Range(0, 4).Select(at => library.AddFace(library.AddItem($"photo{at}", $"2020-05-0{at + 1}T10:00:00"), faces.Face("anna", noise: 0.005))).ToArray();
    library.Fails("faces.keepApart", new { from = new[] { "face_unknown" } }, new[] { ids[0] }, "payload.from");
    var apart = library.Run("faces.keepApart", new { from = new[] { ids[2], ids[3], ids[0] } }, new[] { ids[0], ids[1] });
    var pairs = library.Rows("SELECT face_a_id || '|' || face_b_id FROM face_pairs_apart ORDER BY 1;").ToHashSet();
    string Pair(string a, string b) => string.CompareOrdinal(a, b) < 0 ? $"{a}|{b}" : $"{b}|{a}";
    Require(pairs.SetEquals(new[] { Pair(ids[0], ids[2]), Pair(ids[0], ids[3]), Pair(ids[1], ids[2]), Pair(ids[1], ids[3]) }),
        $"Each chosen face is kept apart from each other face, never from another chosen one; got {string.Join(", ", pairs)}.");
    library.Run("undo", new { changeSetId = apart.ChangeSetId });
    Require(library.Scalar<long>("SELECT COUNT(*) FROM face_pairs_apart;") == 0, "One undo takes back the whole answer.");
  }

  private static void AnswersOnATileCoverItsTwins()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(2);
    var first = library.AddItem("burst1", "2020-05-01T10:00:00");
    var second = library.AddItem("burst2", "2020-05-01T10:00:00");
    var elsewhere = library.AddItem("elsewhere", "2020-06-01T10:00:00");
    var shared = faces.Face("anna", noise: 0.005);
    var a = library.AddFace(first, shared);
    var b = library.AddFace(second, faces.Face("anna", noise: 0.005));
    var c = library.AddFace(elsewhere, faces.Face("anna", noise: 0.005));
    library.Sweep(first, second, elsewhere);
    var twins = library.Rows("SELECT face_id || '|' || coalesce(twin_face_id, 'none') FROM face_people ORDER BY face_id;");
    Require(twins.Contains($"{a}|{a}") && twins.Contains($"{b}|{a}"), "Faces this alike in minnex items of the same capture second are one twin set, named by its first face.");
    Require(!twins.Any(row => row.StartsWith(c, StringComparison.Ordinal) && !row.EndsWith("none", StringComparison.Ordinal)), "A face of another moment is not a twin, however alike.");

    var anna = library.Person("Anna");
    library.Run("faces.assign", new { personId = anna }, new[] { b });
    Require(library.Rows("SELECT face_id FROM face_answers WHERE answer = 'person' ORDER BY face_id;").SequenceEqual(new[] { a, b }.Order(StringComparer.Ordinal)), "An answer on a tile covers its twins.");
    var ben = library.Person("Ben");
    library.Run("faces.assign", new { personId = ben, twins = false }, new[] { a }, surface: "photo_faces");
    Require(library.Scalar<string>("SELECT person_id FROM face_answers WHERE face_id = $id;", ("$id", b)) == anna && library.Scalar<string>("SELECT person_id FROM face_answers WHERE face_id = $id;", ("$id", a)) == ben, "The sheet of one photo answers for one face.");
  }

  /// <summary>
  /// 312 faces confirmed at once on a person's Faces tab, each with a twin (a copy of its photo), in a library of
  /// 100,000 faces: one command writes an answer on every face and twin as one change set, and one undo takes it all
  /// back, each well within a second however many faces the library holds.
  /// </summary>
  private static void ConfirmingHundredsOfFacesIsOneQuickWrite()
  {
    const int LibraryFaces = 100_000;
    const int Chosen = 312;
    using var library = new FaceTestLibrary();
    var items = Enumerable.Range(0, 12).Select(index => library.AddItem($"many{index}", "2020-05-01T10:00:00")).ToArray();
    static string Face(int index) => $"face_many_{index:D6}";
    using (var connection = library.Open())
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      command.CommandText = """
          INSERT INTO faces (id, minnex_item_id, detection_source, state, box_x, box_y, box_w, box_h, px, score, detector_model, created_at, updated_at)
          VALUES ($id, $item, 'auto', 'current', 0.5, 0.4, 0.2, 0.25, 120, 0.95, 'test', '2026-09-29T10:00:00.000Z', '2026-09-29T10:00:00.000Z');
          """;
      var id = command.Parameters.Add("$id", SqliteType.Text);
      var item = command.Parameters.Add("$item", SqliteType.Text);
      for (var index = 0; index < LibraryFaces; index++)
      {
        id.Value = Face(index);
        item.Value = items[index % items.Length];
        command.ExecuteNonQuery();
      }

      // Face 2n is chosen; face 2n + 1 is its twin.
      command.Parameters.Clear();
      command.CommandText = "INSERT INTO face_people (face_id, twin_face_id, updated_at) VALUES ($face, $twin, '2026-09-29T10:00:00.000Z');";
      var face = command.Parameters.Add("$face", SqliteType.Text);
      var twin = command.Parameters.Add("$twin", SqliteType.Text);
      for (var index = 0; index < Chosen * 2; index++)
      {
        face.Value = Face(index);
        twin.Value = Face(index - (index % 2));
        command.ExecuteNonQuery();
      }

      transaction.Commit();
    }

    var anna = library.Person("Anna");
    var chosen = Enumerable.Range(0, Chosen).Select(index => Face(index * 2)).ToArray();
    var watch = System.Diagnostics.Stopwatch.StartNew();
    var confirm = library.Run("faces.assign", new { personId = anna }, chosen, surface: "person_page");
    var confirmed = watch.Elapsed;
    Require(library.Scalar<long>("SELECT COUNT(*) FROM face_answers WHERE person_id = $person;", ("$person", anna)) == Chosen * 2, "Every chosen face and its twin is the person.");
    Require(library.Scalar<long>("SELECT COUNT(DISTINCT change_set_id) FROM intent_changes WHERE target_kind = 'face' AND person_id = $person;", ("$person", anna)) == 1, "The answers are one change set.");
    Require(confirm.AffectedMinnexItemIds.Count == items.Length, "The answers record the photos the faces are in.");
    watch.Restart();
    library.Run("undo", new { changeSetId = confirm.ChangeSetId }, surface: "person_page");
    var undone = watch.Elapsed;
    Require(library.Scalar<long>("SELECT COUNT(*) FROM face_answers WHERE person_id = $person;", ("$person", anna)) == 0, "One undo takes every answer back.");
    Console.WriteLine($"{Chosen} faces with their twins confirmed among {LibraryFaces:N0} faces in {confirmed.TotalMilliseconds:F0} ms, undone in {undone.TotalMilliseconds:F0} ms.");
    Require(confirmed < TimeSpan.FromSeconds(1) && undone < TimeSpan.FromSeconds(1), $"Confirming {Chosen} faces and undoing it each take well under a second: {confirmed.TotalMilliseconds:F0} ms and {undone.TotalMilliseconds:F0} ms.");
  }

  private static void TakingAFaceAwayFromItsOwnerLeavesNobody()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(3);
    var item = library.AddItem("a");
    var owned = library.AddFace(item, faces.Face("anna"));
    var suggested = library.AddFace(library.AddItem("b"), faces.Face("carl"));
    var anna = library.Person("Anna");
    var ben = library.Person("Ben");
    library.Run("faces.assign", new { personId = anna }, new[] { owned });
    library.Run("faces.takeAway", new { personId = anna }, new[] { owned }, surface: "person_page");
    Require(library.Scalar<string>("SELECT answer FROM face_answers WHERE face_id = $id;", ("$id", owned)) == "none", "A face taken from its owner is nobody named here.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM face_person_rejections WHERE face_id = $id AND person_id = $person;", ("$id", owned), ("$person", anna)) == 1, "It is not the person any more, and never will be again.");

    library.Run("faces.takeAway", new { personId = ben }, new[] { suggested });
    Require(library.Scalar<long>("SELECT COUNT(*) FROM face_answers WHERE face_id = $id;", ("$id", suggested)) == 0, "A face that is not the person keeps its answer: none.");
    library.Run("faces.takeAway", new { personId = anna, toPersonId = ben }, new[] { owned });
    Require(library.Scalar<string>("SELECT person_id FROM face_answers WHERE face_id = $id;", ("$id", owned)) == ben, "A face moved to someone else is them.");
    library.Fails("faces.takeAway", new { personId = ben, toPersonId = ben }, new[] { owned }, "payload.toPersonId");
    library.Run("faces.assign", new { personId = anna }, new[] { owned });
    Require(library.Scalar<long>("SELECT COUNT(*) FROM face_person_rejections WHERE face_id = $id AND person_id = $person;", ("$id", owned), ("$person", anna)) == 0, "Naming a face takes away the rejection of that person.");
  }

  private static void NamingAGroupAnswersItsFacesAtThatMoment()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(4);
    var ids = new List<string>();
    var items = new List<string>();
    for (var index = 0; index < 5; index++)
    {
      var item = library.AddItem($"g{index}", $"2020-0{index + 1}-10T12:00:00");
      items.Add(item);
      ids.Add(library.AddFace(item, faces.Face("unknown")));
    }

    library.Sweep(items.ToArray());
    var group = library.Scalar<string>("SELECT group_face_id FROM face_people WHERE face_id = $id;", ("$id", ids[0]));
    Require(group is not null && ids.All(id => library.Scalar<string>("SELECT group_face_id FROM face_people WHERE face_id = $id;", ("$id", id)) == group), "Five alike good faces in five photos are one unknown group.");
    var anna = library.Person("Anna");
    library.Fails("faces.nameGroup", new { personId = anna, none = true }, new[] { group! }, "payload.personId");
    library.Fails("faces.nameGroup", new { personId = anna }, new[] { "face_nogroup" }, "targets[0]");
    var named = library.Run("faces.nameGroup", new { personId = anna }, new[] { group! });
    Require(named.LogIds.Count == 5 && library.Rows("SELECT face_id FROM face_answers WHERE person_id = $p ORDER BY face_id;", ("$p", anna)).SequenceEqual(ids.Order(StringComparer.Ordinal)), "Naming a group writes an answer on each of its faces.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM intent_changes WHERE target_id = $group AND field NOT LIKE 'rejection:%' AND target_kind <> 'face';", ("$group", group!)) == 0, "Nothing is stored against the group.");
  }

  private static void MergingPersonsMovesTheirFaceAnswers()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(5);
    var item = library.AddItem("a");
    var face = library.AddFace(item, faces.Face("anna"));
    var rejected = library.AddFace(library.AddItem("b"), faces.Face("anna"));
    var annaB = library.Person("Anna B.");
    var anna = library.Person("Anna Berg");
    library.Run("faces.assign", new { personId = annaB }, new[] { face });
    library.Run("faces.takeAway", new { personId = annaB }, new[] { rejected });
    var merge = library.Run("people.merge", new { intoPersonId = anna }, new[] { annaB }, surface: "person_page");
    Require(library.Scalar<string>("SELECT person_id FROM face_answers WHERE face_id = $id;", ("$id", face)) == anna, "A merge moves the face answers to the person kept.");
    Require(library.Rows("SELECT person_id FROM face_person_rejections WHERE face_id = $id;", ("$id", rejected)).SequenceEqual(new[] { anna }), "A merge moves the rejections too.");
    library.Run("undo", new { changeSetId = merge.ChangeSetId });
    Require(library.Scalar<string>("SELECT person_id FROM face_answers WHERE face_id = $id;", ("$id", face)) == annaB, "Undoing the merge moves the answer back.");
  }

  private static void DrawnFacesAreFacesTheUserMade()
  {
    using var library = new FaceTestLibrary();
    var item = library.AddItem("scan");
    var anna = library.Person("Anna");
    library.Fails("faces.draw", new { box = new[] { 0.5, 0.5, 0, 0.1 }, personId = anna }, new[] { item }, "payload.box");
    library.Fails("faces.draw", new { box = new[] { 0.5, 0.5 }, personId = anna }, new[] { item }, "payload.box");
    var drawn = library.Run("faces.draw", new { box = new[] { 0.3, 0.4, 0.1, 0.12 }, personId = anna }, new[] { item }, surface: "photo_faces");
    var faceId = drawn.Created["faceId"]!.GetValue<string>();
    Require(library.Scalar<string>("SELECT detection_source || '|' || minnex_item_id || '|' || box_w || '|' || coalesce(px, 'none') FROM faces WHERE id = $id;", ("$id", faceId)) == $"manual|{item}|0.1|none", "A drawn face has a box and nothing else.");
    Require(library.Scalar<string>("SELECT person_id FROM face_answers WHERE face_id = $id;", ("$id", faceId)) == anna, "A drawn face names its person.");
    var result = library.Queries.FacesOfItem(item)!;
    var listed = result["faces"]!.AsArray().Single()!;
    Require(listed["source"]!.GetValue<string>() == "manual" && listed["owner"]!["personId"]!.GetValue<string>() == anna, "The photo's faces list the drawn face with its person.");
    library.People.RunPending();
    Require(library.Rows("SELECT person_id || '|' || faced FROM item_people WHERE minnex_item_id = $id;", ("$id", item)).SequenceEqual(new[] { $"{anna}|1" }), "A drawn face puts its person in the photo.");
    library.Run("undo", new { changeSetId = drawn.ChangeSetId });
    Require(library.Scalar<long>("SELECT COUNT(*) FROM faces WHERE id = $id;", ("$id", faceId)) == 0, "Undo removes the drawn face.");
    library.People.RunPending();
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_people WHERE minnex_item_id = $id;", ("$id", item)) == 0, "Without the drawn face nobody is in the photo.");
  }

  private static void HidingAPersonIsLoggedAndUndone()
  {
    using var library = new FaceTestLibrary();
    var anna = library.Person("Anna");
    library.Fails("setPersonHidden", new { }, new[] { anna }, "payload.hidden");
    var hide = library.Run("setPersonHidden", new { hidden = true }, new[] { anna }, surface: "person_page");
    Require(library.Scalar<long>("SELECT hidden FROM persons WHERE id = $id;", ("$id", anna)) == 1, "Hiding a person marks the record.");
    Require(hide.Derivations.Contains("leaves:person") && !hide.Derivations.Contains("veil"), "Hiding a person queues the person leaves, which veil their photos; nothing is assessed again.");
    library.Run("undo", new { changeSetId = hide.ChangeSetId });
    Require(library.Scalar<long>("SELECT coalesce(hidden, 0) FROM persons WHERE id = $id;", ("$id", anna)) == 0, "Undo shows the person again.");
  }

  private static void MatchKeepsNearestFacesAndOpensWithThem()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(6);
    var items = new List<string>();
    var embeddings = new Dictionary<string, sbyte[]>(StringComparer.Ordinal);
    for (var index = 0; index < 60; index++)
    {
      var item = library.AddItem($"m{index}");
      items.Add(item);
      var embedding = faces.Face($"p{index % 7}");
      embeddings[library.AddFace(item, embedding)] = embedding;
    }

    library.Sweep(items.ToArray());
    var stored = StoredLists(library);
    Require(stored.Count == 60, "Every face has its nearest faces stored.");
    RequireExactLists(stored, embeddings, "after the first match");

    // A new start opens the stored lists and learns the same.
    var before = library.Rows("SELECT face_id || '|' || coalesce(suggestion_person_id, '') || '|' || coalesce(group_face_id, '') FROM face_people ORDER BY face_id;");
    library.Reopen();
    library.Sweep(items.Take(1).ToArray());
    var reopened = StoredLists(library);
    Require(reopened.Count == stored.Count && reopened.All(entry => entry.Value.SequenceEqual(stored[entry.Key])), "A library opened again keeps the lists it stored.");
    Require(library.Rows("SELECT face_id || '|' || coalesce(suggestion_person_id, '') || '|' || coalesce(group_face_id, '') FROM face_people ORDER BY face_id;").SequenceEqual(before), "Learning from the stored lists gives what it gave before.");
  }

  private static void MatchFollowsFacesThatArriveAndLeave()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(7);
    var embeddings = new Dictionary<string, sbyte[]>(StringComparer.Ordinal);
    var items = new List<string>();
    for (var index = 0; index < 50; index++)
    {
      var item = library.AddItem($"n{index}");
      items.Add(item);
      var embedding = faces.Face($"q{index % 5}");
      embeddings[library.AddFace(item, embedding)] = embedding;
    }

    library.Sweep(items.ToArray());
    var arrived = new List<string>();
    for (var index = 0; index < 10; index++)
    {
      var item = library.AddItem($"late{index}");
      arrived.Add(item);
      var embedding = faces.Face($"q{index % 5}");
      embeddings[library.AddFace(item, embedding)] = embedding;
    }

    library.Sweep(arrived.ToArray());
    RequireExactLists(StoredLists(library), embeddings, "after faces arrived");

    // Detection removes a face: its row goes, and the lists that named it are searched again.
    var gone = embeddings.Keys.First();
    var goneItem = library.Scalar<string>("SELECT minnex_item_id FROM faces WHERE id = $id;", ("$id", gone));
    using (var connection = library.Open())
    using (var command = connection.CreateCommand())
    {
      FaceRecords.Delete(command, library.Scalar<long>("SELECT ordinal FROM faces WHERE id = $id;", ("$id", gone)), gone);
    }

    embeddings.Remove(gone);
    library.Sweep(goneItem);
    RequireExactLists(StoredLists(library), embeddings, "after a face went");
  }

  private static void LearningSuggestsGroupsAndCountsPeople()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(8);
    var anna = library.Person("Anna Berg");
    var items = new List<string>();
    var annaFaces = new List<string>();
    for (var index = 0; index < 6; index++)
    {
      var item = library.AddItem($"anna{index}", $"2019-0{index + 1}-15T09:00:00");
      items.Add(item);
      annaFaces.Add(library.AddFace(item, faces.Face("anna")));
    }

    var unknownFaces = new List<string>();
    for (var index = 0; index < 5; index++)
    {
      var item = library.AddItem($"unknown{index}", $"2021-0{index + 1}-20T18:00:00");
      items.Add(item);
      unknownFaces.Add(library.AddFace(item, faces.Face("unknown")));
    }

    library.Run("faces.assign", new { personId = anna }, annaFaces.Take(3).ToArray());
    library.Sweep(items.ToArray());
    foreach (var face in annaFaces.Skip(3))
    {
      Require(library.Scalar<string>("SELECT suggestion_person_id FROM face_people WHERE face_id = $id;", ("$id", face)) == anna, "A face like the person's named faces is suggested as them.");
    }

    Require(library.Rows("SELECT DISTINCT group_face_id FROM face_people WHERE face_id IN (SELECT value FROM json_each($ids));", ("$ids", System.Text.Json.JsonSerializer.Serialize(unknownFaces))).Count == 1, "The unknown person's faces form one group.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_people WHERE person_id = $id AND faced = 1;", ("$id", anna)) == 3, "The person is in the three photos of their named faces.");
    Require(library.Scalar<long>("SELECT reference_count FROM person_faces WHERE person_id = $id;", ("$id", anna)) == 3, "Their average face is made of their three named faces.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM face_calibration;") == 1, "The first reference faces calibrate the embedding model.");

    var list = library.Queries.List(null, false, false, 0, 50);
    var row = list["people"]!.AsArray().Single()!;
    Require(row["id"]!.GetValue<string>() == anna && row["photoCount"]!.GetValue<int>() == 3 && row["firstYear"]!.GetValue<int>() == 2019, "people.list gives the person with their photos and years.");
    Require(row["portrait"]?["faceId"] is not null, "A person with named faces has a face portrait.");
    Require(list["naming"]!["facesToConfirm"]!.GetValue<int>() == 3 && list["naming"]!["recurringGroups"]!.GetValue<int>() == 1, "The naming counts count suggested faces and recurring groups.");

    var groups = library.Queries.UnknownGroups(2, 0, 20, 4);
    var group = groups["groups"]!.AsArray().Single()!;
    Require(group["faceCount"]!.GetValue<int>() == 5 && group["days"]!.GetValue<int>() == 5 && group["tiles"]!.AsArray().Count == 4, "people.unknownGroups lists the group with its days and four lead faces.");
    Require(library.Queries.UnknownGroups(6, 0, 20, 4)["groups"]!.AsArray().Count == 0, "Groups seen on fewer days than asked are left out.");

    var own = library.Queries.Faces(anna, null, 0, 50)!;
    Require(own["tiles"]!.AsArray().Count == 3 && own["tiles"]!.AsArray().All(tile => tile!["band"]!.GetValue<string>() == "sure"), "The person's own named faces are Sure.");
    var suggested = library.Queries.Suggestions(anna)!;
    Require(suggested["tileCount"]!.GetValue<int>() == 3, "people.suggestions gives the faces that may be the person.");
    var candidates = library.Queries.Candidates(new[] { annaFaces[4] }, null, null, photoFace: true);
    Require(candidates["candidates"]!.AsArray().First()!["personId"]!.GetValue<string>() == anna, "The person a face looks like is the first candidate.");
    var likeness = library.Queries.Likeness(new[] { unknownFaces[0] }, unknownFaces.Skip(1).Concat(annaFaces).ToArray());
    var ranked = likeness["likeness"]!.AsArray().Select(entry => entry!["faceId"]!.GetValue<string>()).ToList();
    Require(ranked.Take(4).All(unknownFaces.Contains), "Faces alike the selection come first.");
    var person = library.Queries.Get(anna)!;
    Require(person["statistics"]!["photoCount"]!.GetValue<int>() == 3 && person["faceCounts"]!["suggestedFaces"]!.GetValue<int>() == 3, "people.get gives statistics and face counts.");
  }

  private static void ALearnPassWritesItsShareAndTheRestFollows()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(14);
    var items = new List<string>();
    for (var index = 0; index < 12; index++)
    {
      var item = library.AddItem($"share{index}", $"2020-0{index % 9 + 1}-0{index % 7 + 1}T12:00:00");
      items.Add(item);
      library.AddFace(item, faces.Face(index % 2 == 0 ? "left" : "right"));
    }

    var work = items.Select((id, index) => new PipelineWorkItem($"item_{index}", index, null, null, id)).ToList();
    PipelineEngineTestSupport.RunLaneBatch(new MatchFacesStageExecutor(library.Path, library.People), library.Path, "job_faces", "subtask_match", FaceStageContracts.MatchFacesStageId, work, default);
    PipelineEngineTestSupport.RunLaneBatch(new LearnPeopleStageExecutor(library.People, writesPerPass: 5), library.Path, "job_faces", "subtask_learn", FaceStageContracts.LearnPeopleStageId, work, default);
    var written = library.Scalar<long>("SELECT (SELECT COUNT(*) FROM face_people) + (SELECT COUNT(*) FROM item_people) + (SELECT COUNT(*) FROM person_faces);");
    Require(written <= 5, $"A learn pass writes at most its share of rows in the engine write ({written}).");

    library.People.RunPending();
    Require(library.Scalar<long>("SELECT COUNT(*) FROM face_people WHERE group_face_id IS NOT NULL;") == 12, "The rest follows in the people service's own writes.");
    var before = library.Scalar<string>("SELECT group_concat(face_id || ':' || group_face_id, ',') FROM (SELECT * FROM face_people ORDER BY face_id);");
    PipelineEngineTestSupport.RunLaneBatch(new LearnPeopleStageExecutor(library.People, writesPerPass: 5), library.Path, "job_faces", "subtask_learn", FaceStageContracts.LearnPeopleStageId, work, default);
    library.People.RunPending();
    Require(library.Scalar<string>("SELECT group_concat(face_id || ':' || group_face_id, ',') FROM (SELECT * FROM face_people ORDER BY face_id);") == before, "Learning again from the same faces writes the same rows.");
  }

  private static void ALearnPassCommittedAfterAnAnswerIsWrittenOver()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(15);
    var items = new List<string>();
    var face = new List<string>();
    for (var index = 0; index < 6; index++)
    {
      var item = library.AddItem($"late{index}", $"2021-0{index + 1}-01T09:00:00");
      items.Add(item);
      face.Add(library.AddFace(item, faces.Face("frida")));
    }

    library.Sweep(items.ToArray());
    library.People.RunPending();
    var frida = library.Person("Frida");

    var gus = library.Person("Gus");

    // The pass learns the answers of three faces; its writes wait for the writer while the first
    // face is taken back and the third moved to someone else, and the background writes that.
    library.Run("faces.assign", new { personId = frida }, new[] { face[0], face[1], face[2] });
    var pass = library.People.LearnPass(CancellationToken.None);
    library.Run("faces.takeAway", new { personId = frida }, new[] { face[0] });
    library.Run("faces.takeAway", new { personId = frida, toPersonId = gus }, new[] { face[2] });
    library.People.RunPending();
    Require(library.Scalar<string>("SELECT owner_person_id FROM face_people WHERE face_id = $id;", ("$id", face[2])) == gus, "The background writes the moved face before the pass commits.");
    using (var connection = library.Open())
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      pass.Apply(command);
      transaction.Commit();
    }

    library.People.Committed(pass, "sweep", pass.Count);
    library.People.RunPending();
    string Owner(string faceId) => library.Scalar<string>("SELECT coalesce((SELECT owner_person_id FROM face_people WHERE face_id = $id), 'none');", ("$id", faceId));
    Require(Owner(face[0]) == "none", "A face whose answer was taken back while an older pass waited is written as it is now.");
    Require(Owner(face[2]) == gus, "A face the background wrote while an older pass waited keeps the newer value.");
    Require(Owner(face[1]) == frida, "The pass's other rows stay.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_people WHERE person_id = $id;", ("$id", frida)) == 1, "The people of the photos are written as they are now.");
    Require(library.Scalar<long>("SELECT face_count FROM person_faces WHERE person_id = $id;", ("$id", frida)) == 1, "The person's faces are counted as they are now.");
  }

  private static void AnswersAreLearnedAtOnceAndGroupsFollowAPause()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(9);
    var items = new List<string>();
    var unknown = new List<string>();
    for (var index = 0; index < 6; index++)
    {
      var item = library.AddItem($"u{index}", $"2022-0{index + 1}-01T08:00:00");
      items.Add(item);
      unknown.Add(library.AddFace(item, faces.Face("dora")));
    }

    library.Sweep(items.ToArray());
    var group = library.Scalar<string>("SELECT group_face_id FROM face_people WHERE face_id = $id;", ("$id", unknown[0]))!;
    var dora = library.Person("Dora");
    var changesBefore = library.Sink.Changes.Count;
    library.Run("faces.nameGroup", new { personId = dora }, new[] { group });
    var owners = library.People.Read(generation => unknown.Select(face => generation.Session.Owner[generation.RowOfFace[face]]).Distinct().ToList());
    Require(owners.Count == 1 && owners[0] >= 0, "A query after an answer sees it learned.");
    Require(library.Queries.List(null, false, false, 0, 10)["people"]!.AsArray().Single()!["photoCount"]!.GetValue<int>() == 6, "people.list counts the person's photos at once.");
    Require(library.People.RegroupPending, "Groups are formed again after a pause in the answers.");

    library.People.RunPending();
    Require(library.Scalar<long>("SELECT COUNT(*) FROM face_people WHERE owner_person_id = $id AND owner_by = 'user';", ("$id", dora)) == 6, "The owners are written without waiting for a sweep.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_people WHERE person_id = $id;", ("$id", dora)) == 6, "The people of the photos are written.");
    var published = library.Sink.Changes.Skip(changesBefore).ToList();
    Require(published.Count > 0 && published.SelectMany(change => change.MinnexItemIds).Distinct().Count() == 6 && published.All(change => change.Cause == LibraryChangeCause.Write && change.Dimensions!.Contains("person")), "The photos whose people changed are published as a write of the person dimension.");

    Thread.Sleep(PeopleService.RegroupPause + TimeSpan.FromMilliseconds(100));
    library.People.RunPending();
    Require(!library.People.RegroupPending, "After the pause the groups are formed again.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM face_people WHERE group_face_id IS NOT NULL;") == 0, "Named faces leave their group.");
  }

  private static void AutomaticNamesFollowTheSwitch()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(10);
    var erik = library.Person("Erik");
    var items = new List<string>();
    var named = new List<string>();
    for (var index = 0; index < 24; index++)
    {
      var item = library.AddItem($"e{index}", $"2018-{index % 12 + 1:D2}-0{index % 9 + 1}T10:00:00");
      items.Add(item);
      named.Add(library.AddFace(item, faces.Face("erik", noise: 0.025)));
    }

    var open = new List<string>();
    for (var index = 0; index < 3; index++)
    {
      var item = library.AddItem($"open{index}", $"2023-0{index + 1}-01T10:00:00");
      items.Add(item);
      open.Add(library.AddFace(item, faces.Face("erik", noise: 0.025)));
    }

    library.Run("faces.assign", new { personId = erik }, named.ToArray());
    library.Sweep(items.ToArray());
    var automatic = library.Rows("SELECT face_id FROM face_automatic_names WHERE person_id = $id ORDER BY face_id;", ("$id", erik));
    Require(automatic.SequenceEqual(open.Order(StringComparer.Ordinal)), "Faces that every sign agrees on are named automatically.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM face_people WHERE owner_person_id = $id AND owner_by = 'auto';", ("$id", erik)) == 3, "Automatic names make the person the owner.");
    Require(library.Scalar<long>("SELECT reference_count FROM person_faces WHERE person_id = $id;", ("$id", erik)) == 24, "Automatic names never become reference faces.");

    library.Run("settings.set", new { key = "faces.autoNaming", value = "off" }, surface: "settings");
    library.People.RunPending();
    Require(library.Scalar<long>("SELECT COUNT(*) FROM face_people WHERE owner_by = 'auto';") == 0, "Turning automatic naming off takes the names out of use.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM face_automatic_names;") == 3, "The names are kept for when naming is turned on again.");
    library.Run("settings.set", new { key = "faces.autoNaming", value = "on" }, surface: "settings");
    library.People.RunPending();
    Require(library.Scalar<long>("SELECT COUNT(*) FROM face_people WHERE owner_by = 'auto';") == 3, "Turning it on again brings them back.");

    library.Run("faces.takeAway", new { personId = erik }, new[] { open[0] }, surface: "person_page");
    library.People.RunPending();
    Require(library.Scalar<string>("SELECT coalesce((SELECT owner_person_id FROM face_people WHERE face_id = $id), 'none');", ("$id", open[0])) == "none", "A face taken away from an automatic name is nobody named.");
  }

  /// <summary>
  /// Two records of one person, Ida as an adult (24 confirmed faces) and Ida as a child (15, too few to name anyone
  /// by), merged: the merged references name her childhood faces too. Undone, those names go, whether the answers
  /// pause or a learn sweep comes first; the names that held before the merge stay as they were. A merge that is
  /// kept keeps its names.
  /// </summary>
  private static void UndoingAMergeTakesBackTheNamesItMade()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(31);
    faces.LookAlike("child", "adult", 0.7);
    var adult = library.Person("Ida");
    var child = library.Person("Ida as a child");
    var items = new List<string>();
    var adultFaces = new List<string>();
    var childFaces = new List<string>();
    var adultOpen = new List<string>();
    var childOpen = new List<string>();
    string Face(string identity, int index)
    {
      var item = library.AddItem($"{identity}{index}", $"20{10 + (index % 12):D2}-{index % 12 + 1:D2}-1{index % 9}T10:00:00");
      items.Add(item);
      return library.AddFace(item, faces.Face(identity, noise: 0.025));
    }

    for (var index = 0; index < 24; index++)
    {
      adultFaces.Add(Face("adult", index));
    }

    for (var index = 0; index < 15; index++)
    {
      childFaces.Add(Face("child", index));
    }

    for (var index = 0; index < 3; index++)
    {
      adultOpen.Add(Face("adult", 100 + index));
      childOpen.Add(Face("child", 100 + index));
    }

    library.Run("faces.assign", new { personId = adult }, adultFaces.ToArray());
    library.Run("faces.assign", new { personId = child }, childFaces.ToArray());
    library.Sweep(items.ToArray());
    string[] Named(string personId) => library.Rows("SELECT face_id FROM face_automatic_names WHERE person_id = $id ORDER BY face_id;", ("$id", personId)).ToArray();
    string[] NamedAt() => library.Rows("SELECT face_id || '|' || created_at FROM face_automatic_names ORDER BY face_id;").ToArray();
    void AfterThePause()
    {
      library.People.RunPending();
      Thread.Sleep(PeopleService.RegroupPause + TimeSpan.FromMilliseconds(100));
      library.People.RunPending();
    }

    var adultNamed = adultOpen.Order(StringComparer.Ordinal).ToArray();
    Require(Named(adult).SequenceEqual(adultNamed) && Named(child).Length == 0, "Before the merge only the adult faces are named: the childhood record has too few faces to name by.");
    var before = NamedAt();

    var merge = library.Run("people.merge", new { intoPersonId = adult }, new[] { child }, surface: "person_page");
    AfterThePause();
    var mergedNamed = adultOpen.Concat(childOpen).Order(StringComparer.Ordinal).ToArray();
    Require(Named(adult).SequenceEqual(mergedNamed), $"After the merge the childhood faces are named too, got {Named(adult).Length} names.");
    library.Sweep(items.ToArray());
    AfterThePause();
    Require(Named(adult).SequenceEqual(mergedNamed), "A merge that is kept keeps its names through a learn sweep and the next naming pass.");

    // Undone, and a learn sweep reads the stored names before the answers pause.
    library.Run("undo", new { changeSetId = merge.ChangeSetId });
    library.Sweep(items.ToArray());
    AfterThePause();
    Require(Named(adult).SequenceEqual(adultNamed) && Named(child).Length == 0, $"Undoing the merge takes back the names it made, got {string.Join(",", Named(adult))}.");
    Require(NamedAt().SequenceEqual(before), "The names that held before the merge stay as they were written.");
    Require(
        childOpen.All(face => library.Scalar<string>("SELECT coalesce((SELECT owner_person_id FROM face_people WHERE face_id = $id), 'none');", ("$id", face)) == "none"),
        "The childhood faces have no owner again.");

    // Merged again and undone, with only the pause after the answers.
    var again = library.Run("people.merge", new { intoPersonId = adult }, new[] { child }, surface: "person_page");
    AfterThePause();
    Require(Named(adult).SequenceEqual(mergedNamed), "Merged again, the childhood faces are named again.");
    library.Run("undo", new { changeSetId = again.ChangeSetId });
    AfterThePause();
    Require(Named(adult).SequenceEqual(adultNamed) && Named(child).Length == 0, "Undone again, those names go again.");
    Require(NamedAt().SequenceEqual(before), "The names that held stay as they were written.");
    Require(library.People.Read(generation => generation.Session.AutomaticNames.Count) == adultNamed.Length, "The learning state holds the names the library stores.");
  }

  /// <summary>
  /// Two persons who both name faces of their own, Anna Karin and Anna (24 confirmed faces each), merged: the faces
  /// named as either stay named, as the person they went into. Undone, each gets its names back, and the names of
  /// the person merged into stay as they were written. An answer that lands while the naming pass after the undo
  /// runs overtakes the pass; no stored name is taken away meanwhile.
  /// </summary>
  private static void UndoingAMergeGivesBothPersonsTheirNamesBack()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(37);
    faces.LookAlike("young", "older", 0.5);
    var older = library.Person("Anna Karin");
    var young = library.Person("Anna");
    var other = library.Person("Bo");
    var items = new List<string>();
    var olderFaces = new List<string>();
    var youngFaces = new List<string>();
    var olderOpen = new List<string>();
    var youngOpen = new List<string>();
    string Face(string identity, int index)
    {
      var item = library.AddItem($"{identity}{index}", $"20{10 + (index % 12):D2}-{index % 12 + 1:D2}-1{index % 9}T10:00:00");
      items.Add(item);
      return library.AddFace(item, faces.Face(identity, noise: 0.025));
    }

    for (var index = 0; index < 24; index++)
    {
      olderFaces.Add(Face("older", index));
      youngFaces.Add(Face("young", index));
    }

    for (var index = 0; index < 3; index++)
    {
      olderOpen.Add(Face("older", 100 + index));
      youngOpen.Add(Face("young", 100 + index));
    }

    var otherFace = Face("other", 0);
    library.Run("faces.assign", new { personId = older }, olderFaces.ToArray());
    library.Run("faces.assign", new { personId = young }, youngFaces.ToArray());
    library.Sweep(items.ToArray());
    string[] Named(string personId) => library.Rows("SELECT face_id FROM face_automatic_names WHERE person_id = $id ORDER BY face_id;", ("$id", personId)).ToArray();
    string[] NamedAt() => library.Rows("SELECT face_id || '|' || person_id || '|' || created_at FROM face_automatic_names ORDER BY face_id;").ToArray();
    int Held() => library.People.Read(generation => generation.Session.AutomaticNames.Count);
    void AfterThePause()
    {
      library.People.RunPending();
      Thread.Sleep(PeopleService.RegroupPause + TimeSpan.FromMilliseconds(100));
      library.People.RunPending();
    }

    var olderNamed = olderOpen.Order(StringComparer.Ordinal).ToArray();
    var youngNamed = youngOpen.Order(StringComparer.Ordinal).ToArray();
    Require(Named(older).SequenceEqual(olderNamed) && Named(young).SequenceEqual(youngNamed), $"Before the merge each person names their own open faces, got {Named(older).Length} and {Named(young).Length}.");
    var olderBefore = NamedAt().Where(row => row.Contains($"|{older}|", StringComparison.Ordinal)).ToArray();

    var merge = library.Run("people.merge", new { intoPersonId = older }, new[] { young }, surface: "person_page");
    AfterThePause();
    Require(
        Named(older).SequenceEqual(olderOpen.Concat(youngOpen).Order(StringComparer.Ordinal)) && Named(young).Length == 0,
        $"After the merge the faces named as either stay named, as the person they went into, got {string.Join(",", Named(older))}.");
    Require(Held() == NamedAt().Length, "The learning state holds the names the library stores after the merge.");
    var merged = NamedAt();

    library.Run("undo", new { changeSetId = merge.ChangeSetId });
    library.People.RunPending();
    Require(NamedAt().SequenceEqual(merged), "Until the naming pass after the undo, the stored names stay.");

    // An answer about someone else lands inside the naming pass after the undo.
    var overtaken = 0;
    library.People.Regrouped = () =>
    {
      library.People.Regrouped = null;
      overtaken++;
      library.Run("faces.assign", new { personId = other }, new[] { otherFace });
      library.People.CatchUp();
    };
    Thread.Sleep(PeopleService.RegroupPause + TimeSpan.FromMilliseconds(100));
    library.People.RunPending();
    Require(overtaken == 1, "The answer landed inside the naming pass.");
    Require(NamedAt().SequenceEqual(merged), $"A naming pass an answer overtook takes no stored name away, got {NamedAt().Length} of {merged.Length} names.");
    Require(Held() == merged.Length, "The learning state holds the names back that the overtaken pass was checking.");

    AfterThePause();
    Require(Named(older).SequenceEqual(olderNamed), $"Undone, the person merged into keeps only their own names, got {string.Join(",", Named(older))}.");
    Require(Named(young).SequenceEqual(youngNamed), $"Undone, the restored person names their own faces again, got {Named(young).Length} of {youngNamed.Length}.");
    Require(NamedAt().Where(row => row.Contains($"|{older}|", StringComparison.Ordinal)).SequenceEqual(olderBefore), "The names of the person merged into stay as they were written before the merge.");
    Require(Held() == NamedAt().Length, "The learning state holds the names the library stores after the undo.");

    // Merged again and undone, and a learn sweep reads the stored names while the naming pass after the undo runs:
    // the new state checks the same person itself, so the sweep already writes the names that hold.
    var again = library.Run("people.merge", new { intoPersonId = older }, new[] { young }, surface: "person_page");
    AfterThePause();
    Require(Named(young).Length == 0 && Named(older).Length == olderNamed.Length + youngNamed.Length, "Merged again, the faces named as either are named as the person they went into.");
    library.Run("undo", new { changeSetId = again.ChangeSetId });
    library.People.RunPending();
    var swept = 0;
    library.People.Regrouped = () =>
    {
      library.People.Regrouped = null;
      swept++;
      library.Sweep(items.ToArray());
    };
    Thread.Sleep(PeopleService.RegroupPause + TimeSpan.FromMilliseconds(100));
    library.People.RunPending();
    Require(swept == 1, "The learn sweep ran inside the naming pass.");
    Require(Named(older).SequenceEqual(olderNamed) && Named(young).SequenceEqual(youngNamed), $"A learn sweep inside the naming pass after an undo names each person's faces as the person, got {Named(older).Length} and {Named(young).Length}.");
    Require(NamedAt().Where(row => row.Contains($"|{older}|", StringComparison.Ordinal)).SequenceEqual(olderBefore), "The names of the person merged into stay as they were written.");
    AfterThePause();
    Require(NamedAt().Where(row => row.Contains($"|{older}|", StringComparison.Ordinal)).SequenceEqual(olderBefore) && Named(young).SequenceEqual(youngNamed), "The next naming pass leaves the names as they are.");
    Require(Held() == NamedAt().Length, "The learning state holds the names the library stores after the second undo.");
  }

  private static void EvidenceGuardsPortraitsAndRemovals()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(11);
    var item = library.AddItem("a");
    var face = library.AddFace(item, faces.Face("anna"));
    var anna = library.Person("Anna");
    var ben = library.Person("Ben");
    library.Fails("people.update", new { coverFaceId = face }, new[] { anna }, "payload.coverFaceId");
    library.Run("faces.assign", new { personId = anna }, new[] { face });
    library.Run("people.update", new { coverFaceId = face }, new[] { anna }, surface: "person_page");
    Require(library.Scalar<string>("SELECT portrait_face_id FROM persons WHERE id = $id;", ("$id", anna)) == face, "A face the person was named on is their portrait.");
    library.Fails("people.remove", null, new[] { anna }, "targets[0]");
    library.Run("people.remove", null, new[] { ben }, surface: "person_page");
  }

  private static void PersonFacetSourceGivesPeopleAndNobody()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(12);
    var withAnna = library.AddItem("a");
    var withHidden = library.AddItem("b");
    var nobody = library.AddItem("c");
    var anna = library.Person("Anna");
    var hidden = library.Person("Hilde");
    var annaFace = library.AddFace(withAnna, faces.Face("anna"));
    var hiddenFace = library.AddFace(withHidden, faces.Face("hilde"));
    library.Run("faces.assign", new { personId = anna }, new[] { annaFace });
    library.Run("faces.assign", new { personId = hidden }, new[] { hiddenFace });
    library.Run("setPersonHidden", new { hidden = true }, new[] { hidden });
    library.Sweep(withAnna, withHidden);

    var source = new PersonFacetSource();
    var batch = new FacetIndexBatch();
    foreach (var definition in source.Dimensions)
    {
      batch.DefineDimension(definition);
    }

    var ordinals = new Dictionary<string, int>(StringComparer.Ordinal);
    foreach (var id in new[] { withAnna, withHidden, nobody })
    {
      ordinals[id] = library.Scalar<int>("SELECT ordinal FROM minnex_items WHERE id = $id;", ("$id", id));
      batch.AddItem(ordinals[id]);
    }

    using (var connection = library.Open())
    {
      source.Fill(batch, connection, ordinals.Select(entry => new FacetItem(entry.Key, entry.Value)).ToList(), CancellationToken.None);
    }

    var index = new FacetIndex();
    index.Apply(batch);
    Require(index.LeavesOf(ordinals[withAnna], "person").SequenceEqual(new[] { PersonFacetSource.NodeId(anna) }), "A photo with a named face holds the person.");
    Require(index.LeavesOf(ordinals[nobody], "person").SequenceEqual(new[] { PersonFacetSource.NobodyNodeId }), "A photo with nobody holds Nobody named.");
    Require(index.FindNode("person", PersonFacetSource.NodeId(hidden))!.Flags.HasFlag(FacetNodeFlags.Hidden), "A hidden person's value is flagged hidden.");
    Require(index.FindNode("person", PersonFacetSource.NobodyNodeId)!.Flags.HasFlag(FacetNodeFlags.Missing), "Nobody named is the missing value.");
  }

  private static void ViewsCarriedOverAfterAnswersEqualViewsWorkedOutAgain()
  {
    // Enough people that an answer touches only some groups: 150 unknown people with 4 faces each on
    // different days, and some photos of two of them together.
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(12);
    var items = new List<string>();
    var byPerson = Enumerable.Range(0, 151).ToDictionary(person => person, _ => new List<string>());
    for (var person = 0; person < 150; person++)
    {
      for (var index = 0; index < 4; index++)
      {
        var item = library.AddItem($"p{person}_{index}", $"20{10 + index}-0{person % 9 + 1}-1{person % 10}T10:00:00");
        items.Add(item);
        byPerson[person].Add(library.AddFace(item, faces.Face($"person{person}", noise: 0.04), x: 0.3));
        if (index == 0 && person % 10 == 0)
        {
          byPerson[person + 1].Add(library.AddFace(item, faces.Face($"person{person + 1}", noise: 0.04), x: 0.7));
        }
      }
    }

    library.Sweep(items.ToArray());
    var queries = library.Queries;
    _ = queries.List(null, false, false, 0, 10);
    var ada = library.Person("Ada");
    library.Run("faces.assign", new { personId = ada, twins = false }, byPerson[0].Take(3).ToArray());
    library.Run("faces.markStranger", new { twins = false }, byPerson[5].Take(1).ToArray());
    _ = queries.List(null, false, false, 0, 10);
    library.People.Read(generation =>
    {
      var carried = queries.Views(generation);
      var fresh = new PeopleViews(generation, carried.TimeIndex);
      Require(carried.CarriedOver > 0 && carried.CarriedOver < carried.Listings.Count + 10, $"After answers, the listings of untouched groups are carried over ({carried.CarriedOver} of {carried.Listings.Count}).");
      Require(Describe(carried) == Describe(fresh), "Views carried over after answers equal views worked out again.");
      Require(carried.Listings.All(listing => !listing.Group.Faces.Contains(generation.RowOfFace[byPerson[0][0]])), "An answered face leaves the listings at once.");
      Require(carried.OwnedBy(generation.PersonOrdinal(ada)).SequenceEqual(PersonFaceReview.GroupOwners(generation.Session, carried.Listings.Select(listing => listing.Group)).Where(owner => owner.Person == generation.PersonOrdinal(ada))), "The groups clearly a person are those every group's owner names.");
      return 0;
    });
  }

  /// <summary>
  /// Photos going out of sight and coming back move the views of the same learning state: what is counted, the years,
  /// the portraits and the groups shown equal views worked out again, and nothing is read again while nothing moved.
  /// </summary>
  private static void ViewsFollowSightAsViewsWorkedOutAgain()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(21);
    var anna = library.Person("Anna");
    var ben = library.Person("Ben");
    var items = new List<string>();
    var annaFaces = new List<string>();
    var benFaces = new List<string>();
    var strangers = new List<string>();
    for (var index = 0; index < 8; index++)
    {
      var item = library.AddItem($"s{index}", $"20{14 + index}-0{index % 9 + 1}-05T10:00:00", aspectRatio: index % 3 == 0 ? 0.75 : 1.5);
      items.Add(item);
      annaFaces.Add(library.AddFace(item, faces.Face("anna"), x: 0.3, w: 0.15 + (index * 0.03)));
      if (index % 2 == 0)
      {
        benFaces.Add(library.AddFace(item, faces.Face("ben"), x: 0.7, w: 0.2));
      }

      if (index < 5)
      {
        strangers.Add(library.AddFace(item, faces.Face("stranger", noise: 0.02), x: 0.5, w: 0.1));
      }
    }

    library.Run("faces.assign", new { personId = anna }, annaFaces.ToArray());
    library.Run("faces.assign", new { personId = ben }, benFaces.ToArray());
    library.Run("people.update", new { coverFaceId = annaFaces[3] }, new[] { anna }, surface: "person_page");
    library.Sweep(items.ToArray());
    var queries = library.Queries;
    _ = queries.List(null, false, false, 0, 10);
    var reads = queries.OutOfSightReads;
    _ = queries.List(null, false, false, 0, 10);
    Require(queries.OutOfSightReads == reads, "While no photo comes into or goes out of sight, the photos out of sight are not read again.");

    void Sight(string item, int assessed, int outOfSight) => library.Execute(
        """
        INSERT INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector, state, out_of_sight, assessed_at)
        VALUES ($id, $assessed, CASE WHEN $assessed = 0 THEN 'waiting_for_fast_path' END, 'policy', 'faces', 'read', CASE WHEN $assessed = 1 THEN CASE WHEN $out = 1 THEN 'blurred' ELSE 'not_sensitive' END END, $out, $now)
        ON CONFLICT (minnex_item_id) DO UPDATE SET assessed = excluded.assessed, not_assessed_reason = excluded.not_assessed_reason, state = excluded.state, out_of_sight = excluded.out_of_sight;
        """,
        ("$id", item),
        ("$assessed", assessed),
        ("$out", outOfSight),
        ("$now", "2026-09-29T10:00:00.000Z"));

    PeopleViews? first = null;
    void RequireWorkedOutAgain(string when)
    {
      library.People.Read(generation =>
      {
        var views = queries.Views(generation);
        first ??= views;
        var fresh = new PeopleViews(generation, views.TimeIndex, outOfSight: views.OutOfSightItems);
        Require(ReferenceEquals(views.Listings, first.Listings), $"Views moved by sight keep the listings of their learning state ({when}).");
        Require(Describe(views) == Describe(fresh), $"Views moved by sight equal views worked out again ({when}).");
        Require(views.FirstYear.SequenceEqual(fresh.FirstYear) && views.LastYear.SequenceEqual(fresh.LastYear), $"Years moved by sight equal years worked out again ({when}).");
        Require(views.Veiled.SequenceEqual(fresh.Veiled), $"Veils moved by sight equal veils worked out again ({when}).");
        return 0;
      });
    }

    RequireWorkedOutAgain("before");
    Sight(items[0], 1, 1);
    Sight(items[7], 0, 0);
    RequireWorkedOutAgain("the first and last year out of sight");
    Sight(items[3], 1, 1);
    RequireWorkedOutAgain("the chosen portrait out of sight");
    Sight(items[3], 1, 0);
    Sight(items[7], 1, 0);
    RequireWorkedOutAgain("photos back in sight");
    for (var index = 0; index < 5; index++)
    {
      Sight(items[index], 0, 0);
    }

    RequireWorkedOutAgain("every photo of the unknown group waiting for its assessment");
    library.Execute("UPDATE item_sensitivity SET assessed = 1, not_assessed_reason = NULL, state = 'not_sensitive', out_of_sight = 0;");
    RequireWorkedOutAgain("settings that show everything");
    var stamp = queries.SightStamp();
    library.Execute("UPDATE minnex_items SET state = 'deleted' WHERE id = $id;", ("$id", items[5]));
    Require(queries.SightStamp() > stamp, "A minnex item leaving the library moves the sight stamp.");
    stamp = queries.SightStamp();
    library.Execute("UPDATE item_sensitivity SET statistics_id = 'other';");
    Require(queries.SightStamp() == stamp, "A change that keeps every veil does not move the sight stamp.");
  }

  /// <summary>
  /// A library whose links were stored before they were checked: Ada is Bo's parent, Bo is Cy's parent, and Cy, set
  /// last, is Ada's parent. The page of each of them names the cycle with Cy's link first, and the tree leaves that
  /// link out, so it draws Ada over Bo over Cy.
  /// </summary>
  private static void RelationsThatDoNotFitAreShownAndTheTreeLeavesOutTheLikeliestMistake()
  {
    using var library = new FaceTestLibrary();
    var (ada, bo, cy, di) = (library.Person("Ada"), library.Person("Bo"), library.Person("Cy"), library.Person("Di"));
    var links = new[] { (ada, bo, "parent"), (bo, cy, "parent"), (cy, ada, "parent") };
    for (var index = 0; index < links.Length; index++)
    {
      var (a, b, kind) = links[index];
      var (low, high) = string.CompareOrdinal(a, b) < 0 ? (a, b) : (b, a);
      library.Execute(
          """
          INSERT INTO intent_changes (id, change_set_id, seq, actor, target_kind, target_id, target_id2, field, after)
          VALUES ($change, 'intent_change_set_old', $seq, 'user', 'person_pair', $low, $high, 'link', '{}');
          INSERT INTO person_links (person_low_id, person_high_id, person_a_id, person_b_id, kind, how, change_id) VALUES ($low, $high, $a, $b, $kind, 'typed', $change);
          """,
          ("$change", $"intent_change_old_{index}"), ("$seq", index + 1), ("$low", low), ("$high", high), ("$a", a), ("$b", b), ("$kind", kind));
    }

    var queries = library.Queries;
    foreach (var person in new[] { ada, bo, cy })
    {
      var conflicts = queries.Get(person)!["familyConflicts"]!.AsArray();
      Require(conflicts.Count == 1 && conflicts[0]!["kind"]!.GetValue<string>() == "generations" && conflicts[0]!["links"]!.AsArray().Count == 3
          && conflicts[0]!["links"]![0]!["a"]!.GetValue<string>() == cy && conflicts[0]!["links"]![0]!["b"]!.GetValue<string>() == ada,
          $"The page names the cycle with the newest link first; got {conflicts.ToJsonString()}.");
    }

    Require(queries.Get(di)!["familyConflicts"]!.AsArray().Count == 0, "Someone outside it has none.");
    var tree = queries.FamilyTree(ada)!;
    Require(tree["conflicts"]!.AsArray().Count == 1, "The tree says the relations do not fit.");
    var parents = tree["parentOf"]!.AsArray().Select(edge => $"{edge!["from"]!.GetValue<string>()}>{edge["to"]!.GetValue<string>()}").Order(StringComparer.Ordinal).ToArray();
    Require(parents.SequenceEqual(new[] { $"{ada}>{bo}", $"{bo}>{cy}" }.Order(StringComparer.Ordinal)), $"The tree leaves out Cy as Ada's parent; got {string.Join(", ", parents)}.");
    var rows = tree["nodes"]!.AsArray().ToDictionary(node => node!["personId"]!.GetValue<string>(), node => node!["row"]!.GetValue<int>());
    Require(rows[ada] < rows[bo] && rows[bo] < rows[cy], "Each row is under the one above.");
  }

  /// <summary>Everything the people surfaces read of views, as one text to compare.</summary>
  private static string Describe(PeopleViews views) => string.Join(
      Environment.NewLine,
      views.Listings.Select(listing =>
          $"{listing.Group.Key}:{string.Join(",", listing.ReviewOrder)}|{listing.LeadCount}|{listing.Items}|{listing.Days}|{listing.LikelyPerson}|{string.Join(",", listing.OftenWith)}|{string.Join(",", listing.Tagged)}")
      .Append(string.Join(",", views.VisibleListings.Select(listing => listing.Group.Key)))
      .Append(views.Naming.ToString())
      .Append(string.Join(",", views.PhotoCounts))
      .Append(string.Join(",", views.FaceCounts))
      .Append(string.Join(",", views.Portraits.OrderBy(entry => entry.Key).Select(entry => $"{entry.Key}:{entry.Value}"))));

  private static void HiddenPeopleStayOutOfNaming()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(13);
    var hilde = library.Person("Hilde");
    var items = new List<string>();
    var hildeFaces = new List<string>();
    var strangers = new List<string>();
    for (var index = 0; index < 5; index++)
    {
      var item = library.AddItem($"h{index}", $"2020-0{index + 1}-05T10:00:00");
      items.Add(item);
      hildeFaces.Add(library.AddFace(item, faces.Face("hilde"), x: 0.2));
      strangers.Add(library.AddFace(item, faces.Face("stranger"), x: 0.7));
    }

    library.Run("faces.assign", new { personId = hilde }, hildeFaces.ToArray());
    library.Run("setPersonHidden", new { hidden = true }, new[] { hilde });
    library.Sweep(items.ToArray());
    Require(library.Queries.UnknownGroups(1, 0, 20, 4)["groups"]!.AsArray().Count == 0, "Faces in photos a hidden person veils are not shown in naming.");
    Require(library.Queries.Faces(hilde, null, 0, 50)!["tiles"]!.AsArray().Count == 5, "The hidden person's own faces show on their own page.");
  }

  private static void HiddenPeopleAndPhotosOutOfSightFeedNoPeopleSurface()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(17);
    var anna = library.Person("Anna");
    var hilde = library.Person("Hilde");
    var ben = library.Person("Ben");
    var items = new List<string>();
    var annaFaces = new List<string>();
    var hildeFaces = new List<string>();
    for (var index = 0; index < 4; index++)
    {
      var item = library.AddItem($"a{index}", $"2020-0{index + 1}-05T10:00:00");
      items.Add(item);
      annaFaces.Add(library.AddFace(item, faces.Face("anna"), x: 0.3, w: 0.2 + (index * 0.05)));
    }

    for (var index = 0; index < 4; index++)
    {
      var item = library.AddItem($"h{index}", $"2021-0{index + 1}-05T10:00:00");
      items.Add(item);
      hildeFaces.Add(library.AddFace(item, faces.Face("hilde"), x: 0.3));
    }

    var shared = library.AddItem("shared", "2022-01-05T10:00:00");
    items.Add(shared);
    annaFaces.Add(library.AddFace(shared, faces.Face("anna"), x: 0.2, w: 0.5));
    hildeFaces.Add(library.AddFace(shared, faces.Face("hilde"), x: 0.7));
    var loose = library.AddItem("loose", "2022-02-05T10:00:00");
    items.Add(loose);
    var looseFace = library.AddFace(loose, faces.Face("hilde"), x: 0.5);
    library.Run("faces.assign", new { personId = anna }, annaFaces.ToArray());
    library.Run("faces.assign", new { personId = hilde }, hildeFaces.ToArray());
    library.Run("links.add", new { kind = "partner" }, new[] { anna, hilde }, surface: "person_page");
    library.Run("links.add", new { kind = "sibling" }, new[] { anna, ben }, surface: "person_page");
    library.Run("people.update", new { born = "1990-05-17" }, new[] { hilde }, surface: "person_page");
    library.Run("people.update", new { born = "1988-05-17" }, new[] { anna }, surface: "person_page");
    library.Run("setPersonHidden", new { hidden = true }, new[] { hilde });
    library.Sweep(items.ToArray());
    var queries = library.Queries;
    int PhotoCount(string personId) => queries.List(null, false, false, 0, 50)["people"]!.AsArray().Single(person => person!["id"]!.GetValue<string>() == personId)!["photoCount"]!.GetValue<int>();
    Require(PhotoCount(anna) == 4, "A photo with a hidden person counts for nobody else.");
    Require(PhotoCount(hilde) >= 5, "A hidden person counts the photos their own page shows.");

    // A sensitive photo is out of sight for every people surface; a photo not assessed yet is in sight as a flagged photo
    // is while flagged photos are blurred, and a photo the check has written nothing for is too.
    library.Execute(
        """
        INSERT INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector, state, out_of_sight, assessed_at)
        VALUES ($waiting, 0, 'waiting_for_fast_path', 'policy', 'faces', 'pending', NULL, 0, $now),
               ($sensitive, 1, NULL, 'policy', 'faces', 'read', 'blurred', 1, $now),
               ($clean, 1, NULL, 'policy', 'faces', 'read', 'not_sensitive', 0, $now);
        """,
        ("$waiting", items[3]),
        ("$sensitive", items[2]),
        ("$clean", items[1]),
        ("$now", "2026-09-29T10:00:00.000Z"));
    library.Run("settings.set", new { key = IntentSettings.SensitiveEnabled, value = true }, surface: "settings");
    Require(PhotoCount(anna) == 3, "A photo out of sight counts for nobody, as soon as it is out of sight; a photo not assessed yet counts as a flagged photo does.");
    library.Run("settings.set", new { key = IntentSettings.SensitiveFlagged, value = "hide" }, surface: "settings");
    Require(PhotoCount(anna) == 1, "While flagged photos are hidden, the photos not assessed yet are out of sight with them, as soon as the setting says so.");
    Require(queries.Faces(anna, null, 0, 50)!["tiles"]!.AsArray().Count == 1 && queries.Get(anna)!["portrait"]!["minnexItemId"]!.GetValue<string>() == items[1], "Their faces are not reviewed, and no portrait is cut from them.");
    library.Run("settings.set", new { key = IntentSettings.SensitiveFlagged, value = "blur" }, surface: "settings");
    var person = queries.Get(anna)!;
    Require(person["statistics"]!["photoCount"]!.GetValue<int>() == 3, "The person page counts the photos the list counts.");
    var portrait = person["portrait"]!["minnexItemId"]!.GetValue<string>();
    Require(portrait != items[2], "A portrait is never cut from a photo out of sight or one a hidden person veils.");
    Require(queries.Faces(anna, null, 0, 50)!["tiles"]!.AsArray().Count == 3, "Faces in photos out of sight are not reviewed.");
    Require(person["statistics"]!["oftenWith"]!.AsArray().Count == 0, "A hidden person is never often with anyone.");
    Require(person["links"]!.AsArray().All(link => link!["personId"]!.GetValue<string>() != hilde), "Another person's page never links to a hidden person.");
    Require(person["links"]!.AsArray().Any(link => link!["personId"]!.GetValue<string>() == ben), "The other links stay.");
    var tree = queries.FamilyTree(anna)!;
    Require(tree["nodes"]!.AsArray().All(node => node!["personId"]!.GetValue<string>() != hilde), "A hidden person is never in the family tree.");
    Require(tree["nodes"]!.AsArray().Any(node => node!["personId"]!.GetValue<string>() == ben), "The rest of the family stays in the tree.");
    Require(queries.Get(hilde)!["links"]!.AsArray().Any(link => link!["personId"]!.GetValue<string>() == anna), "The hidden person's own page keeps their links.");

    var candidates = queries.Candidates(new[] { looseFace }, null, null, photoFace: true)["candidates"]!.AsArray();
    Require(candidates.All(candidate => candidate!["personId"]!.GetValue<string>() != hilde), "A hidden person is never offered as a name.");
    var looseFaces = queries.FacesOfItem(loose)!["faces"]!.AsArray();
    Require(looseFaces.All(face => face!["suggestion"] is null || face["suggestion"]!["personId"]!.GetValue<string>() != hilde), "A face is never suggested as a hidden person.");

    using (var connection = library.Open())
    {
      var context = Minnex.Photos.Sidecar.Stories.StoryLibraryContext.Load(connection);
      var days = context.SpecialDays().For(new DateOnly(2024, 5, 17), null);
      Require(days.Any(day => day.Id == $"birthday:{anna}") && days.All(day => !day.Id.Contains(hilde, StringComparison.Ordinal)), "A hidden person has no birthday among the special days; others keep theirs.");
    }
  }

  /// <summary>Each face's stored list as (neighbour face id, similarity) pairs, nearest first.</summary>
  private static SortedDictionary<string, List<(string Face, float Similarity)>> StoredLists(FaceTestLibrary library)
  {
    var ids = library.Rows("SELECT ordinal || '|' || id FROM faces;").Select(row => row.Split('|')).ToDictionary(parts => int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture), parts => parts[1]);
    var lists = new SortedDictionary<string, List<(string, float)>>(StringComparer.Ordinal);
    foreach (var row in library.Rows("SELECT f.id, hex(n.neighbors) FROM face_neighbors AS n JOIN faces AS f ON f.ordinal = n.face_ordinal ORDER BY f.id;"))
    {
      var parts = row.Split('|');
      var blob = Convert.FromHexString(parts[1]);
      var list = new List<(string, float)>();
      for (var offset = 0; offset < blob.Length; offset += FaceLibrary.NeighborBytes)
      {
        list.Add((ids[BitConverter.ToInt32(blob, offset)], unchecked((sbyte)blob[offset + 4]) / 127f));
      }

      lists[parts[0]] = list;
    }

    return lists;
  }

  /// <summary>
  /// Each stored list holds the face's 32 nearest faces by a brute-force comparison of the stored
  /// embeddings: the same similarities at each place, and the same faces wherever no other face
  /// ties with the last one.
  /// </summary>
  private static void RequireExactLists(SortedDictionary<string, List<(string Face, float Similarity)>> stored, Dictionary<string, sbyte[]> embeddings, string when)
  {
    var ids = embeddings.Keys.ToList();
    Require(stored.Keys.SequenceEqual(ids.Order(StringComparer.Ordinal)), $"Every current face has a stored list {when}.");
    foreach (var id in ids)
    {
      var all = ids
          .Where(other => other != id)
          .Select(other => (Id: other, Cosine: FaceEmbedder.Cosine(embeddings[id], embeddings[other])))
          .OrderByDescending(entry => entry.Cosine)
          .ToList();
      var expected = all.Take(FaceLibrary.K).ToList();
      var list = stored[id];
      Require(list.Count == expected.Count, $"The list of {id} holds {expected.Count} faces {when}.");
      for (var index = 0; index < expected.Count; index++)
      {
        Require(Math.Abs(list[index].Similarity - expected[index].Cosine) <= 0.6f / 127f, $"Place {index} of the list of {id} has the brute-force similarity {when}.");
      }

      var cutoff = expected[^1].Cosine;
      var clear = expected.Where(entry => entry.Cosine > cutoff + 1e-4f).Select(entry => entry.Id).ToHashSet(StringComparer.Ordinal);
      Require(clear.All(face => list.Any(entry => entry.Face == face)), $"The list of {id} holds every face clearly nearer than the last {when}.");
    }
  }
}
