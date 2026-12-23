using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;

/// <summary>The person registry: persons, other names, circles, links, dates, merging and removing.</summary>
internal static class IntentPeopleTests
{
  public static void Run()
  {
    PersonsAreCreatedAndUpdatedFieldByField();
    LifeDatesAreYearsOrDatesAndBirthComesFirst();
    OtherNamesAndCirclesAreOneKeyPerElement();
    PortraitsMustBeThePersonsOwnFace();
    TheUserIsALibrarySetting();
    FirstTimeSetMeCanBeUndoneAndClearMeTogglesCleanly();
    OneLinkPerPairReadFromEitherSide();
    ARelationshipToTheUserAddsTheCircle();
    RejectedSuggestionsMatchTheirInverse();
    DatesNameOneOrTwoPersons();
    MergingMovesEveryRowAndUndoRestoresBothPersons();
    MergingCoalescesOverlappingHomeStaysAndUndoRestoresBoth();
    MergingKeepsTheChosenNameAndFillsWhatTheSurvivorLacks();
    NotTheSamePersonIsKeptPerPairAndFollowsMerges();
    RemovingKeepsTheRecordAndRestores();
    ABirthdayFromContactsIsRefusedPerPersonAndUndone();
    APersonKeepsTheRecordsOfOtherAppsTheyAreLinkedTo();
    AReferenceHasThreePartsWithoutColons();
    AContactIsLinkedToOnePerson();
    ALinkIsTakenAwayAndUndone();
    LinksThatFollowedFromAWrongLinkGoWithItAndComeBackWithItsUndo();
    ALinkThatDoesNotFitTheFamilyIsNotSaved();
    AnUndoThatWouldBringBackLinksThatDoNotFitIsRefused();
    FamilyConflictsNameTheirLinksWithTheLikeliestMistakeFirst();
    ALibraryFromBeforeWholeReferencesGainsThem();
    Console.WriteLine("Intent people tests passed.");
  }

  private static void PersonsAreCreatedAndUpdatedFieldByField()
  {
    using var library = new IntentTestLibrary();
    library.Fails("people.create", new { name = " " }, null, "payload.name");
    library.Fails("people.create", new { name = new string('n', 201) }, null, "payload.name");
    var created = library.Run("people.create", new { name = "Anna Berg" }, surface: "people_page");
    var anna = created.Created["personId"]!.GetValue<string>();
    Require(created.AffectedPersonIds.SequenceEqual(new[] { anna }), "The result names the created person.");
    Require(library.Scalar<string>("SELECT name || '|' || state || '|' || created_by FROM persons WHERE id = $id;", ("$id", anna)) == "Anna Berg|active|user", "A person is created with its name, active, by the user.");

    var update = library.Run("people.update", new { sex = "f", favourite = true, born = "1980" }, new[] { anna }, surface: "person_page");
    Require(update.LogIds.Count == 3, "One change per field.");
    Require(library.Scalar<string>("SELECT sex || '|' || favourite || '|' || born FROM persons WHERE id = $id;", ("$id", anna)) == "f|1|1980", "The fields are stored.");
    library.Run("people.update", new { sex = (string?)null, favourite = false }, new[] { anna });
    Require(library.Scalar<string>("SELECT coalesce(sex, 'none') || '|' || coalesce(favourite, 'none') FROM persons WHERE id = $id;", ("$id", anna)) == "none|none", "Null clears gender words; no longer a favourite clears the flag.");
    var undo = library.Run("undo", new { changeSetId = update.ChangeSetId });
    Require(undo.Revert!.Reverted == 1 && undo.Revert.ChangedSince == 2, "Undoing the first update reverts the birth year and leaves the two fields a later change set again.");
    Require(library.Scalar<string>("SELECT coalesce(sex, 'none') || '|' || coalesce(favourite, 'none') || '|' || coalesce(born, 'none') FROM persons WHERE id = $id;", ("$id", anna)) == "none|none|none", "Every field is back to no value.");
    library.Fails("people.update", new { hidden = true }, new[] { anna }, "payload.hidden");
    library.Fails("people.update", new { sex = "x" }, new[] { anna }, "payload.sex");
    library.Fails("people.update", new { name = "x" }, new[] { "person_unknown" }, "targets[0]");

    var undoCreate = library.Run("undo", new { changeSetId = created.ChangeSetId });
    Require(undoCreate.Revert!.Reverted == 2 && library.Scalar<string>("SELECT coalesce(state, 'none') FROM persons WHERE id = $id;", ("$id", anna)) == "none", "Undoing the creation leaves a row without a state: the person does not exist.");
    library.Fails("people.update", new { name = "Anna" }, new[] { anna }, "targets[0]");
  }

  private static void LifeDatesAreYearsOrDatesAndBirthComesFirst()
  {
    using var library = new IntentTestLibrary();
    var person = Person(library, "Anna");
    library.Fails("people.update", new { born = "80" }, new[] { person }, "payload.born");
    library.Fails("people.update", new { born = "1799" }, new[] { person }, "payload.born");
    library.Fails("people.update", new { born = "2027" }, new[] { person }, "payload.born");
    library.Fails("people.update", new { born = "1980-02-30" }, new[] { person }, "payload.born");
    library.Run("people.update", new { born = "1930-05-20", died = "2010" }, new[] { person });
    library.Fails("people.update", new { died = "1930-05-19" }, new[] { person }, "payload.died");
    library.Run("people.update", new { died = "1930" }, new[] { person });
    Require(library.Scalar<string>("SELECT died FROM persons WHERE id = $id;", ("$id", person)) == "1930", "A death year alone reaches to 31 December, so it may equal the birth year.");
    library.Run("people.update", new { born = "" }, new[] { person });
    Require(library.Scalar<string>("SELECT coalesce(born, 'none') FROM persons WHERE id = $id;", ("$id", person)) == "none", "An empty value removes the birth value.");
  }

  private static void OtherNamesAndCirclesAreOneKeyPerElement()
  {
    using var library = new IntentTestLibrary();
    var person = Person(library, "Anna");
    library.Run("people.update", new { alsoCalled = new[] { "Annie", "Nana" }, circles = new[] { "Family", "Hiking" } }, new[] { person });
    var change = library.Run("people.update", new { alsoCalled = new[] { "annie", "Anna B." }, circles = new[] { "Hiking" } }, new[] { person });
    Require(library.Rows("SELECT alias_key || '|' || alias FROM person_aliases ORDER BY alias_key;").SequenceEqual(new[] { "anna b.|Anna B.", "annie|annie" }), "Other names are replaced element by element; letter case makes no new name, the latest spelling stays.");
    Require(library.Rows("SELECT circle_name FROM person_circles;").SequenceEqual(new[] { "Hiking" }), "Circles are replaced element by element.");
    Require(change.LogIds.Count == 4, "Only the elements added, respelt or taken away are changes.");
    Require(library.Scalar<long>("SELECT COUNT(DISTINCT field) FROM intent_changes WHERE field LIKE 'alias:%' OR field LIKE 'circle:%';") == 5, "Each element is its own key.");
  }

  private static void PortraitsMustBeThePersonsOwnFace()
  {
    using var library = new IntentTestLibrary();
    var person = Person(library, "Anna");
    library.Fails("people.update", new { coverFaceId = "face_1" }, new[] { person }, "payload.coverFaceId");
    library.Evidence.FaceOwners["face_1"] = person;
    var portrait = library.Run("people.update", new { coverFaceId = "face_1" }, new[] { person });
    Require(library.Scalar<string>("SELECT portrait_face_id FROM persons WHERE id = $id;", ("$id", person)) == "face_1", "The portrait is stored.");
    Require(library.Scalar<string>("SELECT action FROM intent_change_sets WHERE id = $id;", ("$id", portrait.ChangeSetId)) == "person.set_portrait", "It records person.set_portrait.");
  }

  private static void TheUserIsALibrarySetting()
  {
    using var library = new IntentTestLibrary();
    var anna = Person(library, "Anna");
    var ben = Person(library, "Ben");
    library.Run("people.setMe", targets: new[] { anna }, surface: "people_page");
    Require(library.Scalar<string>("SELECT value FROM library_settings WHERE key = 'people.me';") == $"\"{anna}\"", "This is me is the library setting people.me.");
    library.Run("settings.set", new { key = "people.me", value = ben }, surface: "settings");
    Require(library.Scalar<string>("SELECT value FROM library_settings WHERE key = 'people.me';") == $"\"{ben}\"", "settings.set can name another person.");
    library.Fails("settings.set", new { key = "people.me", value = "person_unknown" }, null, "payload.value", surface: "settings");
    library.Fails("settings.set", new { key = "people.me", value = (string?)null }, null, "payload.value", surface: "settings");
  }

  private static void OneLinkPerPairReadFromEitherSide()
  {
    using var library = new IntentTestLibrary();
    var anna = Person(library, "Anna");
    var ben = Person(library, "Ben");
    library.Fails("links.add", new { kind = "sister" }, new[] { anna, ben }, "payload.kind");
    library.Fails("links.add", new { kind = "sibling" }, new[] { anna, anna }, "targets[1]");
    library.Run("links.add", new { kind = "parent" }, new[] { anna, ben }, surface: "person_page");
    var replaced = library.Run("links.add", new { kind = "grandparent" }, new[] { ben, anna }, surface: "person_page");
    Require(library.Rows("SELECT person_a_id || '|' || person_b_id || '|' || kind || '|' || how FROM person_links;").SequenceEqual(new[] { $"{ben}|{anna}|grandparent|typed" }), "Two persons have one link; a new link replaces the old one.");
    var before = library.Scalar<string>("SELECT before FROM intent_changes WHERE id = $id;", ("$id", replaced.LogIds[0]));
    Require(before.Contains("\"kind\":\"parent\"", StringComparison.Ordinal), "The replaced link is the change's value before.");
    Require(IntentPeopleCommands.InverseKinds["grandparent"] == "grandchild" && IntentPeopleCommands.InverseKinds["auncle"] == "nibling" && IntentPeopleCommands.InverseKinds["siblinginlaw"] == "siblinginlaw", "From the other side a link reads with its inverse kind.");
    Require(IntentSchema.LinkKinds.All(kind => IntentPeopleCommands.InverseKinds[IntentPeopleCommands.InverseKinds[kind]] == kind), "Every kind's inverse has that kind as its inverse.");
    library.Run("links.remove", targets: new[] { anna, ben });
    Require(library.Scalar<long>("SELECT COUNT(*) FROM person_links;") == 0, "Removing the link removes the pair's row.");
    library.Fails("links.remove", null, new[] { anna, ben }, "targets");
  }

  private static void ARelationshipToTheUserAddsTheCircle()
  {
    using var library = new IntentTestLibrary();
    var me = Person(library, "Me");
    var anna = Person(library, "Anna");
    var ben = Person(library, "Ben");
    library.Run("people.setMe", targets: new[] { me });
    library.Run("links.add", new { kind = "sibling", how = "relationship_to_me" }, new[] { anna, me });
    library.Run("links.add", new { kind = "neighbour" }, new[] { ben, me });
    Require(library.Rows("SELECT person_id || '|' || circle_name FROM person_circles;").SequenceEqual(new[] { $"{anna}|Family" }), "A family relationship to the user puts the person in Family; a neighbour gets no circle.");
  }

  private static void RejectedSuggestionsMatchTheirInverse()
  {
    using var library = new IntentTestLibrary();
    var first = Person(library, "Anna");
    var second = Person(library, "Ben");
    var (low, high) = string.CompareOrdinal(first, second) < 0 ? (first, second) : (second, first);
    library.Run("links.rejectSuggestion", new { kind = "parent" }, new[] { high, low }, surface: "people_page");
    Require(library.Rows("SELECT person_a_id || '|' || person_b_id || '|' || kind FROM person_link_rejections;").SequenceEqual(new[] { $"{low}|{high}|child" }), "\"high is low's parent\" is stored as \"low is high's child\".");
    var again = library.Run("links.rejectSuggestion", new { kind = "child" }, new[] { low, high }, surface: "people_page");
    Require(again.ChangeSetId is null, "The inverse suggestion is the same rejection.");
  }

  private static void DatesNameOneOrTwoPersons()
  {
    using var library = new IntentTestLibrary();
    var anna = Person(library, "Anna");
    var ben = Person(library, "Ben");
    library.Fails("dates.add", new { date = "2001-06", kind = "anniversary" }, new[] { anna }, "payload.date");
    library.Fails("dates.add", new { date = "2001-06-16", kind = "wedding" }, new[] { anna }, "payload.kind");
    library.Fails("dates.add", new { date = "2001-06-16", kind = "anniversary", withPersonId = anna }, new[] { anna }, "payload.withPersonId");
    var added = library.Run("dates.add", new { date = "2001-06-16", kind = "anniversary", label = "Wedding day", withPersonId = ben }, new[] { anna });
    var dateId = added.Created["dateId"]!.GetValue<string>();
    Require(library.Scalar<string>("SELECT person_id || '|' || kind || '|' || date || '|' || label || '|' || with_person_id FROM person_dates;") == $"{anna}|anniversary|2001-06-16|Wedding day|{ben}", "A date keeps its kind, label and second person.");
    library.Run("dates.remove", new { dateId }, new[] { ben });
    Require(library.Scalar<long>("SELECT COUNT(*) FROM person_dates;") == 0, "Either person can remove their date.");
    library.Fails("dates.remove", new { dateId }, new[] { anna }, "payload.dateId");
  }

  private static void MergingMovesEveryRowAndUndoRestoresBothPersons()
  {
    using var library = new IntentTestLibrary();
    var me = Person(library, "Anna B.");
    var anna = Person(library, "Anna Berg");
    var ben = Person(library, "Ben");
    var cleo = Person(library, "Cleo");
    library.Run("people.setMe", targets: new[] { me });
    library.Run("links.add", new { kind = "sibling" }, new[] { me, ben });
    library.Run("links.add", new { kind = "partner" }, new[] { me, anna });
    library.Run("links.add", new { kind = "friend" }, new[] { anna, cleo });
    library.Run("links.add", new { kind = "cousin" }, new[] { me, cleo });
    library.Run("links.rejectSuggestion", new { kind = "parent" }, new[] { me, cleo });
    library.Run("dates.add", new { date = "2001-06-16", kind = "met", withPersonId = ben }, new[] { me });
    library.Run("people.update", new { alsoCalled = new[] { "Annie" }, circles = new[] { "Hiking" } }, new[] { me });
    var home = library.Run("homes.add", new { kind = "home", stays = new[] { new { personId = anna } } }, new[] { me }).Created["homeId"]!.GetValue<string>();
    var other = library.Run("homes.add", new { kind = "cabin", stays = new[] { new { personId = me } } }, new[] { ben }).Created["homeId"]!.GetValue<string>();
    library.Run("workplaces.add", new { name = "Mill", people = new[] { new { personId = me, from = "2010-01" } } });
    string[] tables =
    {
      "SELECT person_low_id || '|' || person_high_id || '|' || person_a_id || '|' || person_b_id || '|' || kind FROM person_links ORDER BY 1;",
      "SELECT person_a_id || '|' || person_b_id || '|' || kind FROM person_link_rejections ORDER BY 1;",
      "SELECT id || '|' || person_id || '|' || coalesce(with_person_id, '') FROM person_dates ORDER BY 1;",
      "SELECT person_id || '|' || alias FROM person_aliases ORDER BY 1;",
      "SELECT person_id || '|' || circle_name FROM person_circles ORDER BY 1;",
      "SELECT id || '|' || kind || '|' || state FROM homes ORDER BY 1;",
      "SELECT id || '|' || home_id || '|' || person_id || '|' || state FROM home_stays ORDER BY 1;",
      "SELECT id || '|' || person_id FROM workplace_stints ORDER BY 1;",
      "SELECT key || '|' || value FROM library_settings ORDER BY 1;",
      "SELECT id || '|' || coalesce(merged_into_person_id, '') || '|' || coalesce(state, '') FROM persons ORDER BY 1;",
    };
    var before = tables.Select(sql => library.Rows(sql)).ToArray();

    library.Fails("people.merge", new { intoPersonId = me }, new[] { me }, "payload.intoPersonId");
    var merge = library.Run("people.merge", new { intoPersonId = anna }, new[] { me }, surface: "person_page");
    Require(library.Scalar<string>("SELECT merged_into_person_id FROM persons WHERE id = $id;", ("$id", me)) == anna, "The merged person points at the surviving person.");
    Require(library.Rows("SELECT person_a_id || '|' || person_b_id || '|' || kind FROM person_links ORDER BY kind;").SequenceEqual(new[] { $"{anna}|{cleo}|friend", $"{anna}|{ben}|sibling" }), "Links move to the survivor; the link between the two goes; of two links with one person the first stored stays.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM person_link_rejections WHERE person_a_id = $id OR person_b_id = $id;", ("$id", me)) == 0, "Rejections move to the survivor.");
    Require(library.Scalar<string>("SELECT person_id FROM person_dates;") == anna, "Dates move to the survivor.");
    Require(library.Rows("SELECT alias FROM person_aliases WHERE person_id = $id ORDER BY alias_key;", ("$id", anna)).SequenceEqual(new[] { "Anna B.", "Annie" }) && library.Rows("SELECT circle_name FROM person_circles WHERE person_id = $id ORDER BY circle_key;", ("$id", anna)).SequenceEqual(new[] { "Family", "Hiking" }), "Other names and circles move to the survivor, next to the circles it had, and the merged person's name becomes another name.");
    Require(library.Rows("SELECT person_id FROM home_stays WHERE home_id = $id AND state = 'active' ORDER BY person_id;", ("$id", home)).SequenceEqual(new[] { anna }), "Identical duplicate stays on a shared home collapse to one stay on the survivor.");
    Require(library.Rows("SELECT person_id FROM home_stays WHERE home_id = $id AND state = 'active' ORDER BY person_id;", ("$id", other)).SequenceEqual(new[] { anna, ben }.Order(StringComparer.Ordinal)), "Co-resident stays move cleanly to the survivor.");
    Require(library.Scalar<string>("SELECT person_id FROM workplace_stints;") == anna, "Stints move to the survivor.");
    Require(library.Scalar<string>("SELECT value FROM library_settings WHERE key = 'people.me';") == $"\"{anna}\"", "\"Me\" moves to the survivor.");
    Require(merge.Derivations.Contains("face_owners"), "A merge queues what face intent queues.");
    var throughMerged = library.Run("people.update", new { favourite = true }, new[] { me });
    Require(throughMerged.AffectedPersonIds.SequenceEqual(new[] { anna }), "A command on the merged person's id applies to the person it was merged into.");

    library.Run("undo", new { changeSetId = merge.ChangeSetId });
    library.Run("people.update", new { favourite = false }, new[] { anna });
    var after = tables.Select(sql => library.Rows(sql)).ToArray();
    for (var index = 0; index < tables.Length; index++)
    {
      Require(before[index].SequenceEqual(after[index]), $"Undo of the merge restores every row exactly: {tables[index]}\nbefore: {string.Join("; ", before[index])}\nafter: {string.Join("; ", after[index])}");
    }
  }

  private static void MergingCoalescesOverlappingHomeStaysAndUndoRestoresBoth()
  {
    using var library = new IntentTestLibrary();
    var anna = Person(library, "Anna Lund");
    var duplicate = Person(library, "Anna L.");

    // Overlapping non-identical stays at homeOverlap (2000-01..2010-12 and 2005-01..2015-12) -> coalesce to 2000-01..2015-12.
    var homeOverlap = library.Run("homes.add", new
    {
      kind = "home",
      label = "Fjellveien 12",
      makeRoom = false,
      stays = new object[]
      {
        new { personId = anna, from = "2000-01", to = "2010-12" },
        new { personId = duplicate, from = "2005-01", to = "2015-12" },
      },
    }).Created["homeId"]!.GetValue<string>();

    // Disjoint stays at homeDisjoint (1980-01..1985-12 and 1990-01..1995-12) -> preserved as 2 separate stays.
    var homeDisjoint = library.Run("homes.add", new
    {
      kind = "home",
      label = "Parkveien 4",
      makeRoom = false,
      stays = new object[]
      {
        new { personId = anna, from = "1980-01", to = "1985-12" },
        new { personId = duplicate, from = "1990-01", to = "1995-12" },
      },
    }).Created["homeId"]!.GetValue<string>();

    // Bridged stays at homeBridged (anna has 2000-01..2004-12 and 2012-01..2015-12; duplicate has 2004-06..2012-06) -> single 2000-01..2015-12 stay.
    var homeBridged = library.Run("homes.add", new
    {
      kind = "home",
      label = "Granveien 8",
      makeRoom = false,
      stays = new object[]
      {
        new { personId = anna, from = "2000-01", to = "2004-12" },
        new { personId = anna, from = "2012-01", to = "2015-12" },
        new { personId = duplicate, from = "2004-06", to = "2012-06" },
      },
    }).Created["homeId"]!.GetValue<string>();

    const string staySnapshotSql = "SELECT id || '|' || home_id || '|' || person_id || '|' || coalesce(from_month, '') || '|' || coalesce(to_month, '') || '|' || state FROM home_stays ORDER BY id;";
    var beforeStays = library.Rows(staySnapshotSql);

    var merge = library.Run("people.merge", new { intoPersonId = anna }, new[] { duplicate }, surface: "person_page");

    Require(library.Rows("SELECT from_month || '|' || to_month FROM home_stays WHERE home_id = $h AND person_id = $p AND state = 'active' ORDER BY from_month;", ("$h", homeOverlap), ("$p", anna))
        .SequenceEqual(new[] { "2000-01|2015-12" }),
        "Overlapping non-identical stays coalesce into one merged span on the survivor.");
    Require(library.Rows("SELECT from_month || '|' || to_month FROM home_stays WHERE home_id = $h AND person_id = $p AND state = 'active' ORDER BY from_month;", ("$h", homeDisjoint), ("$p", anna))
        .SequenceEqual(new[] { "1980-01|1985-12", "1990-01|1995-12" }),
        "Disjoint stays at the same home stay separate after merge.");
    Require(library.Rows("SELECT from_month || '|' || to_month FROM home_stays WHERE home_id = $h AND person_id = $p AND state = 'active' ORDER BY from_month;", ("$h", homeBridged), ("$p", anna))
        .SequenceEqual(new[] { "2000-01|2015-12" }),
        "A stay bridging two of the survivor's stays coalesces all three into one span.");

    // Subsequent homes.update on all three homes succeeds cleanly (no leftover overlap invariant violation).
    var rename = library.Run("homes.update", new { label = "Fjellveien 12B" }, new[] { homeOverlap });
    library.Run("homes.update", new { label = "Granveien 8B" }, new[] { homeBridged });
    library.Run("undo", new { changeSetId = rename.ChangeSetId });
    library.Run("undo", new { changeSetId = merge.ChangeSetId });

    var afterUndo = library.Rows(staySnapshotSql);
    Require(beforeStays.SequenceEqual(afterUndo), $"Undo of overlapping-stay merge restores every stay row identically.\nbefore: {string.Join("; ", beforeStays)}\nafter: {string.Join("; ", afterUndo)}");
  }

  private static void MergingKeepsTheChosenNameAndFillsWhatTheSurvivorLacks()
  {
    using var library = new IntentTestLibrary();
    var mine = Person(library, "Mona Lien");
    var filed = Person(library, "Mona Lien Dahl");
    library.Run("people.update", new { born = "1975", sex = "f", alsoCalled = new[] { "Mona L." } }, new[] { filed });
    library.Run("people.update", new { died = "2020-03-01" }, new[] { mine });
    var person = "SELECT name || '|' || coalesce(born, '') || '|' || coalesce(died, '') || '|' || coalesce(sex, '') FROM persons WHERE id = $id;";
    var aliases = "SELECT alias FROM person_aliases WHERE person_id = $id ORDER BY alias_key;";
    var before = library.Rows(person, ("$id", mine));
    var beforeAliases = library.Rows(aliases, ("$id", mine));

    library.Fails("people.merge", new { intoPersonId = mine, name = new string('n', 201) }, new[] { filed }, "payload.name");
    var merge = library.Run("people.merge", new { intoPersonId = mine, name = "Mona Lien Dahl" }, new[] { filed }, surface: "people_page");
    Require(library.Rows(person, ("$id", mine)).Single() == "Mona Lien Dahl|1975|2020-03-01|f", "The survivor takes the chosen name, and the birth and gender words it had not.");
    Require(library.Rows(aliases, ("$id", mine)).SequenceEqual(new[] { "Mona L.", "Mona Lien" }), "The name it had becomes another name; the merged person's other names follow; the kept name is not also another name.");
    Require(library.Scalar<string>("SELECT label FROM intent_change_sets WHERE id = $id;", ("$id", merge.ChangeSetId)) == "Merged into Mona Lien Dahl", "The notice names the person by the kept name.");

    library.Run("undo", new { changeSetId = merge.ChangeSetId });
    Require(library.Rows(person, ("$id", mine)).SequenceEqual(before) && library.Rows(aliases, ("$id", mine)).SequenceEqual(beforeAliases), "Undo takes back the name, the other names and the fields filled.");
    Require(library.Scalar<string>("SELECT coalesce(merged_into_person_id, 'none') FROM persons WHERE id = $id;", ("$id", filed)) == "none", "Undo restores the merged person.");

    // A death before the survivor's birth is not taken over.
    var young = Person(library, "Young");
    var old = Person(library, "Old");
    library.Run("people.update", new { born = "1990" }, new[] { young });
    library.Run("people.update", new { died = "1950" }, new[] { old });
    library.Run("people.merge", new { intoPersonId = young }, new[] { old });
    Require(library.Rows(person, ("$id", young)).Single() == "Young|1990||", "A death before the birth is left out.");
    Require(library.Rows(aliases, ("$id", young)).SequenceEqual(new[] { "Old" }), "Without a chosen name the survivor keeps its own and the merged name becomes another name.");
  }

  private static void NotTheSamePersonIsKeptPerPairAndFollowsMerges()
  {
    using var library = new IntentTestLibrary();
    var anna = Person(library, "Anna");
    var annie = Person(library, "Annie");
    var hanna = Person(library, "Hanna");
    library.Fails("people.rejectSame", null, new[] { anna }, "targets");
    library.Fails("people.rejectSame", null, new[] { anna, anna }, "targets[1]");
    var rejection = library.Run("people.rejectSame", targets: new[] { hanna, anna }, surface: "people_page");
    var pairs = "SELECT person_low_id || '|' || person_high_id FROM person_same_rejections ORDER BY 1;";
    string Pair(string a, string b) => string.CompareOrdinal(a, b) < 0 ? $"{a}|{b}" : $"{b}|{a}";
    Require(library.Rows(pairs).SequenceEqual(new[] { Pair(anna, hanna) }), "Not the same is one row per pair, smaller id first.");
    Require(library.Scalar<string>("SELECT action || '|' || label FROM intent_change_sets WHERE id = $id;", ("$id", rejection.ChangeSetId)) == "person.reject_same|Same-person suggestion not offered again", "It records its action and says it in the history.");
    library.Run("people.rejectSame", targets: new[] { anna, annie });

    var merge = library.Run("people.merge", new { intoPersonId = annie }, new[] { anna });
    Require(library.Rows(pairs).SequenceEqual(new[] { Pair(annie, hanna) }), "The survivor is not the same as whom the merged person was not; the answer between the two goes.");
    library.Run("undo", new { changeSetId = merge.ChangeSetId });
    Require(library.Rows(pairs).SequenceEqual(new[] { Pair(anna, annie), Pair(anna, hanna) }.Order(StringComparer.Ordinal)), "Undo of the merge restores both answers.");
    library.Run("undo", new { changeSetId = rejection.ChangeSetId });
    Require(library.Rows(pairs).SequenceEqual(new[] { Pair(anna, annie) }), "Undo offers the pair again.");
  }

  private static void RemovingKeepsTheRecordAndRestores()
  {
    using var library = new IntentTestLibrary();
    var person = Person(library, "Anna");
    var named = library.Run("people.create", new { name = "From files" }, origin: IntentActor.Engine, surface: "engine").Created["personId"]!.GetValue<string>();
    library.Fails("people.remove", null, new[] { named }, "targets[0]");
    library.Evidence.PeopleInPhotos.Add(person);
    library.Fails("people.remove", null, new[] { person }, "targets[0]");
    library.Evidence.PeopleInPhotos.Clear();
    var removed = library.Run("people.remove", targets: new[] { person });
    Require(library.Scalar<string>("SELECT state FROM persons WHERE id = $id;", ("$id", person)) == "removed", "A removed person keeps the record with the state removed.");
    library.Fails("links.add", new { kind = "friend" }, new[] { person, named }, "targets[0]");
    library.Run("undo", new { changeSetId = removed.ChangeSetId });
    Require(library.Scalar<string>("SELECT state FROM persons WHERE id = $id;", ("$id", person)) == "active", "Undo restores the person.");
  }

  private static void ABirthdayFromContactsIsRefusedPerPersonAndUndone()
  {
    using var library = new IntentTestLibrary();
    var anna = Person(library, "Anna Berg");
    library.Fails("people.rejectContactOffer", new { type = "birthday", value = "1980-02-30" }, new[] { anna }, "payload.value");
    library.Fails("people.rejectContactOffer", new { type = "birthday", value = "03-12" }, new[] { anna }, "payload.value");
    library.Fails("people.rejectContactOffer", new { type = "phone", value = "123" }, new[] { anna }, "payload.type");
    library.Fails("people.rejectContactOffer", new { type = "birthday", value = "--03-12" }, null, "targets");
    var refused = library.Run("people.rejectContactOffer", new { type = "birthday", value = "--03-12" }, new[] { anna }, surface: "people_page");
    var keys = "SELECT person_id || '|' || offer_key FROM person_offer_rejections ORDER BY 1;";
    Require(library.Rows(keys).SequenceEqual(new[] { $"{anna}|contact-birthday|--03-12" }), "A no is kept for the person and the contact's birthday.");
    Require(library.Scalar<string>("SELECT action || '|' || label FROM intent_change_sets WHERE id = $id;", ("$id", refused.ChangeSetId)) == "person.reject_offer|Birthday not suggested again", "It records its action and its label.");
    Require(library.Scalar<string>("SELECT coalesce(born, 'none') FROM persons WHERE id = $id;", ("$id", anna)) == "none", "A no changes nothing about the person.");
    library.Run("people.rejectContactOffer", new { type = "address", value = "Storgata 5, 0155 Oslo" }, new[] { anna });
    Require(library.Rows(keys).Contains($"{anna}|contact-address|Storgata 5, 0155 Oslo"), "A no to an address is kept the same way.");
    library.Run("undo", new { changeSetId = refused.ChangeSetId });
    Require(!library.Rows(keys).Contains($"{anna}|contact-birthday|--03-12"), "Undo offers the birthday again.");
  }

  private static void APersonKeepsTheRecordsOfOtherAppsTheyAreLinkedTo()
  {
    using var library = new IntentTestLibrary();
    var contact = new { app = "contacts", kind = "person", id = "person_1" };
    var created = library.Run("people.create", new { name = "Anna Berg", contactRef = contact }, surface: "people_page");
    var anna = created.Created["personId"]!.GetValue<string>();
    var links = "SELECT person_id || '|' || contact_key || '|' || contact_ref FROM person_contacts ORDER BY 1;";
    Require(library.Rows(links).SequenceEqual(new[] { $$"""{{anna}}|contacts:person:person_1|{"app":"contacts","kind":"person","id":"person_1"}""" }),
        "A person created from a contact keeps the contact's reference whole, under app:kind:id.");
    library.Fails("people.create", new { name = "Bo", contactRef = new { app = "contacts", kind = "person" } }, null, "payload.contactRef.id");
    library.Fails("people.update", new { contactRef = "person_1" }, new[] { anna }, "payload.contactRef");
    library.Fails("people.update", new { contact = "contacts:person:person_1" }, new[] { anna }, "payload.contact");

    var linked = library.Run("people.update", new { contactRef = new { app = "health", kind = "athlete", id = "a/1" } }, new[] { anna }, surface: "person_page");
    Require(library.Rows(links).Count == 2 && library.Rows(links).Contains($$"""{{anna}}|health:athlete:a/1|{"app":"health","kind":"athlete","id":"a/1"}"""), "A person can be linked to records of several apps.");
    library.Run("people.update", new { contactRef = contact }, new[] { anna });
    Require(library.Rows(links).Count == 2, "Linking the same record again keeps one row.");
    using (var connection = PipelineSqlite.OpenRead(library.Path))
    {
      var registry = PeopleRegistry.Read(connection);
      Require(registry.Contacts[anna].Select(reference => reference.Key).SequenceEqual(["contacts:person:person_1", "health:athlete:a/1"]), "The person's records in other apps are read back as references.");
    }

    library.Run("undo", new { changeSetId = linked.ChangeSetId });
    Require(library.Rows(links).Count == 1, "Undo takes the link away.");
  }

  /// <summary>A reference is three parts, none empty, too long or with a colon: in a command, in the library and in a key.</summary>
  private static void AReferenceHasThreePartsWithoutColons()
  {
    using var library = new IntentTestLibrary();
    var anna = Person(library, "Anna Berg");
    library.Fails("people.update", new { contactRef = new { app = "contacts", kind = "person", id = "" } }, new[] { anna }, "payload.contactRef.id");
    library.Fails("people.update", new { contactRef = new { app = "contacts", kind = " ", id = "person_1" } }, new[] { anna }, "payload.contactRef.kind");
    var colon = library.Fails("people.update", new { contactRef = new { app = "contacts", kind = "person", id = "a:b" } }, new[] { anna }, "payload.contactRef.id");
    Require(colon.Message == "id cannot hold ':'.", "The refusal says what is wrong: " + colon.Message);
    library.Fails("people.update", new { contactRef = new { app = new string('a', 201), kind = "person", id = "person_1" } }, new[] { anna }, "payload.contactRef.app");
    library.Fails("people.update", new { contactRef = new { app = "contacts", kind = "person", id = "person_1", name = "Anna" } }, new[] { anna }, "payload.contactRef.name");
    library.Fails("people.update", new { removeContactRef = new { app = "contacts", kind = "person", id = "" } }, new[] { anna }, "payload.removeContactRef.id");

    Require(ContactRef.FromJson(JsonNode.Parse("""{"app":"contacts","kind":"person","id":"a:b"}""")) is null
            && ContactRef.FromJson(JsonNode.Parse("""{"app":"contacts","kind":"person","id":""}""")) is null
            && ContactRef.FromJson(JsonNode.Parse("""{"app":"contacts","kind":"person","id":" p1 "}""")) == ContactRef.Person("p1"), "A stored reference follows the same rules.");
    Require(ContactRef.FromKey("contacts:person:p1") == ContactRef.Person("p1") && ContactRef.FromKey("contacts:person") is null
            && ContactRef.FromKey("a:b:c:d") is null && ContactRef.FromKey("a::c") is null && ContactRef.FromKey(" a:b:c") is null, "A key splits back into its parts, and only a key of three parts does.");
    Require(JsonSerializer.Serialize(ContactRef.Person("p1")) == """{"App":"contacts","Kind":"person","Id":"p1"}""", "An answer carries the parts, not the key.");
  }

  /// <summary>
  /// A record of another app is linked to one person: a second link is refused, naming the person who has it unless they are
  /// hidden. A merge takes the link along, and the lookup by the record names the first link made when an old library has two.
  /// </summary>
  private static void AContactIsLinkedToOnePerson()
  {
    using var library = new IntentTestLibrary();
    var contact = new { app = "contacts", kind = "person", id = "person_1" };
    var anna = library.Run("people.create", new { name = "Anna Berg", contactRef = contact }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var refused = library.Fails("people.create", new { name = "Anna B", contactRef = contact }, null, "payload.contactRef");
    Require(refused.Message == "This contact is linked to Anna Berg already.", "The refusal names the person who has the contact: " + refused.Message);
    var bo = Person(library, "Bo Berg");
    library.Fails("people.update", new { contactRef = contact }, new[] { bo }, "payload.contactRef");
    library.Run("setPersonHidden", new { hidden = true }, new[] { anna }, surface: "person_page");
    var hidden = library.Fails("people.update", new { contactRef = contact }, new[] { bo }, "payload.contactRef");
    Require(hidden.Message == "This contact is linked to someone else already.", "A hidden person is not named: " + hidden.Message);
    library.Run("setPersonHidden", new { hidden = false }, new[] { anna }, surface: "person_page");

    var cy = Person(library, "Cy Berg");
    library.Run("people.merge", new { intoPersonId = cy }, new[] { anna }, surface: "person_page");
    Require(library.Rows("SELECT person_id || '|' || contact_key FROM person_contacts;").SequenceEqual(new[] { $"{cy}|contacts:person:person_1" }), "A merge takes the link to the survivor.");
    Require(LinkedTo(library, ContactRef.Person("person_1")) == cy, "The record names the survivor.");
    library.Fails("people.update", new { contactRef = contact }, new[] { bo }, "payload.contactRef");

    Execute(library, """INSERT INTO person_contacts (person_id, contact_key, contact_ref, change_id) VALUES ($id, 'contacts:person:person_1', '{"app":"contacts","kind":"person","id":"person_1"}', 'intent_change_000000');""", bo);
    Require(LinkedTo(library, ContactRef.Person("person_1")) == bo, "Of two links to one record, the first made answers, every time.");
  }

  /// <summary>
  /// Ada is set as Bo's parent by mistake. The suggestions that followed from it are accepted with what they followed
  /// from: Cy, Ada's parent, as Bo's grandparent, and Di, Ada's sibling, as Bo's aunt or uncle. Removing the wrong link
  /// takes those with it in one change set and leaves the links set on their own; undo brings all three back, and redo
  /// (the undo of the undo) takes them out again.
  /// </summary>
  private static void LinksThatFollowedFromAWrongLinkGoWithItAndComeBackWithItsUndo()
  {
    using var library = new IntentTestLibrary();
    var (ada, bo, cy, di) = (Person(library, "Ada"), Person(library, "Bo"), Person(library, "Cy"), Person(library, "Di"));
    library.Run("links.add", new { kind = "parent" }, new[] { cy, ada }, surface: "person_page");
    library.Run("links.add", new { kind = "sibling" }, new[] { di, ada }, surface: "person_page");
    library.Run("links.add", new { kind = "parent" }, new[] { ada, bo }, surface: "person_page");
    object Because(params (string A, string B, string Kind)[] links) => new { kind = "family_suggestion", because = links.Select(link => new { a = link.A, b = link.B, kind = link.Kind }).ToArray() };
    library.Run("links.add", new { kind = "grandparent", how = "family_suggestion", reason = Because((ada, bo, "parent"), (cy, ada, "parent")) }, new[] { cy, bo }, surface: "person_page");
    library.Run("links.add", new { kind = "auncle", how = "family_suggestion", reason = Because((ada, bo, "parent"), (di, ada, "sibling")) }, new[] { di, bo }, surface: "person_page");
    library.Fails("links.add", new { kind = "cousin", how = "family_suggestion", reason = Because((cy, di, "sibling")) }, new[] { cy, di }, "payload.reason");
    string Links() => string.Join(", ", library.Rows("SELECT person_a_id || ' ' || kind || ' ' || person_b_id FROM person_links ORDER BY 1;"));
    var all = Links();

    var removed = library.Run("links.remove", targets: new[] { ada, bo });
    Require(Links() == string.Join(", ", new[] { $"{cy} parent {ada}", $"{di} sibling {ada}" }.Order(StringComparer.Ordinal)), $"The links that followed from the wrong one go with it; got {Links()}.");
    Require(removed.LogIds.Count == 3 && library.Scalar<string>("SELECT label FROM intent_change_sets WHERE id = $id;", ("$id", removed.ChangeSetId)) == "Relationship removed, with 2 links that followed from it", "They go in the same change set, and its label says so.");

    var undo = library.Run("undo", new { changeSetId = removed.ChangeSetId });
    Require(undo.Revert!.Reverted == 3 && Links() == all, $"Undo brings back the link and the links that followed from it; got {Links()}.");
    library.Run("undo", new { changeSetId = undo.ChangeSetId });
    Require(Links() == string.Join(", ", new[] { $"{cy} parent {ada}", $"{di} sibling {ada}" }.Order(StringComparer.Ordinal)), "Redo, the undo of the undo, takes them out again.");

    // Changing the wrong link to another kind takes the links that followed from it too.
    library.Run("undo", new { changeSetId = removed.ChangeSetId });
    library.Run("links.add", new { kind = "sibling" }, new[] { ada, bo }, surface: "person_page");
    Require(Links() == string.Join(", ", new[] { $"{cy} parent {ada}", $"{di} sibling {ada}", $"{ada} sibling {bo}" }.Order(StringComparer.Ordinal)), $"A link changed to another kind takes the links that followed from it; got {Links()}.");
  }

  /// <summary>
  /// A link that would make the family contradict itself is not saved, and the message names the links it does not fit:
  /// a cycle of parents, a third parent, and an in-law the family gives as another.
  /// </summary>
  private static void ALinkThatDoesNotFitTheFamilyIsNotSaved()
  {
    using var library = new IntentTestLibrary();
    var (ada, bo, cy, ed, fi, gu) = (Person(library, "Ada"), Person(library, "Bo"), Person(library, "Cy"), Person(library, "Ed"), Person(library, "Fi"), Person(library, "Gu"));
    library.Run("links.add", new { kind = "parent" }, new[] { ada, bo }, surface: "person_page");
    library.Run("links.add", new { kind = "parent" }, new[] { bo, cy }, surface: "person_page");
    var before = library.Scalar<long>("SELECT COUNT(*) FROM person_links;");
    var cycle = library.Fails("links.add", new { kind = "parent" }, new[] { cy, ada }, "targets", surface: "person_page");
    Require(cycle.Message.StartsWith("It does not fit the family: Cy is Ada’s parent, ", StringComparison.Ordinal) && cycle.Message.Contains("Ada is Bo’s parent", StringComparison.Ordinal) && cycle.Message.Contains("Bo is Cy’s parent", StringComparison.Ordinal),
        $"A cycle of parents is not saved, and its links are named with the new one first; got {cycle.Message}");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM person_links;") == before, "Nothing is stored.");

    library.Run("links.add", new { kind = "parent" }, new[] { ed, bo }, surface: "person_page");
    var third = library.Fails("links.add", new { kind = "parent" }, new[] { fi, bo }, "targets", surface: "person_page");
    Require(third.Message.StartsWith("It does not fit the family: Fi is Bo’s parent", StringComparison.Ordinal) && third.Message.Contains("Ada is Bo’s parent", StringComparison.Ordinal) && third.Message.Contains("Ed is Bo’s parent", StringComparison.Ordinal), $"A third parent is not saved; got {third.Message}");

    library.Run("links.add", new { kind = "partner" }, new[] { gu, bo }, surface: "person_page");
    var inLaw = library.Fails("links.add", new { kind = "siblinginlaw" }, new[] { gu, ada }, "targets", surface: "person_page");
    Require(inLaw.Message.StartsWith("It does not fit the family: Gu is Ada’s sibling-in-law", StringComparison.Ordinal), $"An in-law the family gives as another (Gu is Ada's child-in-law) is not saved; got {inLaw.Message}");
    library.Run("links.add", new { kind = "childinlaw" }, new[] { gu, ada }, surface: "person_page");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM person_links WHERE kind = 'childinlaw';") == 1, "The in-law the family gives is saved.");
  }

  /// <summary>
  /// Ada is Bo's parent and Bo is Cy's. Bo's link to Cy is removed, and Cy is then set as Ada's parent. Undoing the
  /// removal would make a cycle of parents: the undo keeps nothing and says which links do not fit.
  /// </summary>
  private static void AnUndoThatWouldBringBackLinksThatDoNotFitIsRefused()
  {
    using var library = new IntentTestLibrary();
    var (ada, bo, cy) = (Person(library, "Ada"), Person(library, "Bo"), Person(library, "Cy"));
    library.Run("links.add", new { kind = "parent" }, new[] { ada, bo }, surface: "person_page");
    library.Run("links.add", new { kind = "parent" }, new[] { bo, cy }, surface: "person_page");
    var removed = library.Run("links.remove", targets: new[] { bo, cy });
    library.Run("links.add", new { kind = "parent" }, new[] { cy, ada }, surface: "person_page");
    var links = string.Join(", ", library.Rows("SELECT person_a_id || ' ' || kind || ' ' || person_b_id FROM person_links ORDER BY 1;"));
    var refused = library.Fails("undo", new { changeSetId = removed.ChangeSetId }, null, "targets");
    Require(refused.Message.StartsWith("It would bring back relations that do not fit the family:", StringComparison.Ordinal) && refused.Message.Contains("Bo is Cy’s parent", StringComparison.Ordinal), $"The undo is refused with the links that do not fit; got {refused.Message}");
    Require(string.Join(", ", library.Rows("SELECT person_a_id || ' ' || kind || ' ' || person_b_id FROM person_links ORDER BY 1;")) == links
        && library.Scalar<long>("SELECT COUNT(*) FROM intent_change_sets WHERE reverts_change_set_id = $id;", ("$id", removed.ChangeSetId)) == 0, "The refused undo keeps nothing.");
  }

  /// <summary>The conflicts of a family: each once, its links with the one in the most conflicts, then the newest, first.</summary>
  private static void FamilyConflictsNameTheirLinksWithTheLikeliestMistakeFirst()
  {
    // 0 parent 1, 1 parent 2, 2 parent 0: a cycle. 3 and 4 are 1's other parents: four parents.
    var links = new[]
    {
      new Minnex.Photos.Sidecar.People.PersonLink(0, 1, Minnex.Photos.Sidecar.People.RelationshipKind.Parent),
      new Minnex.Photos.Sidecar.People.PersonLink(1, 2, Minnex.Photos.Sidecar.People.RelationshipKind.Parent),
      new Minnex.Photos.Sidecar.People.PersonLink(2, 0, Minnex.Photos.Sidecar.People.RelationshipKind.Parent),
      new Minnex.Photos.Sidecar.People.PersonLink(3, 1, Minnex.Photos.Sidecar.People.RelationshipKind.Parent),
      new Minnex.Photos.Sidecar.People.PersonLink(1, 4, Minnex.Photos.Sidecar.People.RelationshipKind.Child),
      new Minnex.Photos.Sidecar.People.PersonLink(5, 6, Minnex.Photos.Sidecar.People.RelationshipKind.Friend),
    };
    var conflicts = Minnex.Photos.Sidecar.People.FamilyConflicts.Find(links, link => link.A * 10 + link.B);
    Require(conflicts.Count == 2, $"A cycle and four parents; got {conflicts.Count}.");
    var parents = conflicts.Single(conflict => conflict.Kind == Minnex.Photos.Sidecar.People.FamilyConflictKind.MoreThanTwoParents);
    Require(parents.Links.Count == 3 && parents.Links[0] == links[0], $"0 is a parent in both conflicts, so it comes first; got {string.Join(" ", parents.Links)}.");
    var cycle = conflicts.Single(conflict => conflict.Kind == Minnex.Photos.Sidecar.People.FamilyConflictKind.Generations);
    Require(cycle.Links.Count == 3 && cycle.Links[0] == links[0] && cycle.Links.Skip(1).SequenceEqual(new[] { links[2], links[1] }), $"The cycle names its three links, the newest after the shared one; got {string.Join(" ", cycle.Links)}.");
    Require(Minnex.Photos.Sidecar.People.FamilyConflicts.Find(links.Take(2).Append(links[5])).Count == 0, "A family that fits has no conflict, and a friend is never part of one.");
  }

  /// <summary>Not this contact: the link is taken away, the contact can be linked to another person, and Undo links it again.</summary>
  private static void ALinkIsTakenAwayAndUndone()
  {
    using var library = new IntentTestLibrary();
    var contact = new { app = "contacts", kind = "person", id = "person_1" };
    var anna = library.Run("people.create", new { name = "Anna Berg", contactRef = contact }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var links = "SELECT person_id || '|' || contact_key FROM person_contacts ORDER BY 1;";
    library.Fails("people.update", new { removeContactRef = new { app = "contacts", kind = "person", id = "person_2" } }, new[] { anna }, "payload.removeContactRef");
    var unlinked = library.Run("people.update", new { removeContactRef = contact }, new[] { anna }, surface: "person_page");
    Require(library.Rows(links).Count == 0 && LinkedTo(library, ContactRef.Person("person_1")) is null, "The link is taken away.");
    var bo = Person(library, "Bo Berg");
    var relinked = library.Run("people.update", new { contactRef = contact }, new[] { bo }, surface: "person_page");
    Require(library.Rows(links).SequenceEqual(new[] { $"{bo}|contacts:person:person_1" }), "A contact taken away from one person can be linked to another.");
    library.Run("undo", new { changeSetId = relinked.ChangeSetId });
    library.Run("undo", new { changeSetId = unlinked.ChangeSetId });
    Require(library.Rows(links).SequenceEqual(new[] { $"{anna}|contacts:person:person_1" }), "Undo links the person to the contact again.");
  }

  /// <summary>
  /// A library made before references were kept whole (person_contacts without contact_ref) gains the column when the
  /// schema is applied at its start, with each row's reference read from its key and every row kept. A change recorded
  /// before then, whose value is {}, is put back whole, and a reference that cannot be read is left out of the answers.
  /// </summary>
  private static void ALibraryFromBeforeWholeReferencesGainsThem()
  {
    using var library = new IntentTestLibrary();
    var anna = Person(library, "Anna Berg");
    var bo = Person(library, "Bo Berg");
    var table = IntentSchema.Part.Statements.Single(statement => statement.Contains("CREATE TABLE IF NOT EXISTS person_contacts (", StringComparison.Ordinal));
    var old = string.Join('\n', table.Split('\n').Where(line => !line.Contains("contact_ref", StringComparison.Ordinal)));
    Require(old != table, "The schema text of before is made from this one.");
    using (var connection = library.Open())
    using (var command = connection.CreateCommand())
    {
      command.CommandText = $"""
          DROP TABLE person_contacts;
          {old}
          CREATE INDEX IF NOT EXISTS idx_person_contacts_key ON person_contacts(contact_key);
          INSERT INTO person_contacts (person_id, contact_key, change_id) VALUES
              ('{anna}', 'contacts:person:person_1', 'c1'), ('{anna}', 'notes:card:x/1', 'c2'), ('{bo}', 'an old key', 'c3');
          """;
      command.ExecuteNonQuery();
    }

    Require(library.Scalar<long>("SELECT COUNT(*) FROM pragma_table_info('person_contacts') WHERE name = 'contact_ref';") == 0, "The library is as one made before.");
    for (var start = 0; start < 2; start++)
    {
      using var connection = library.Open();
      using var transaction = connection.BeginTransaction();
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      TestLibrarySchema.Apply(command);
      transaction.Commit();
    }

    var rows = "SELECT person_id || '|' || contact_key || '|' || contact_ref FROM person_contacts ORDER BY 1;";
    var expected = new[]
    {
      $$"""{{anna}}|contacts:person:person_1|{"app":"contacts","kind":"person","id":"person_1"}""",
      $$"""{{anna}}|notes:card:x/1|{"app":"notes","kind":"card","id":"x/1"}""",
      $"{bo}|an old key|{{}}",
    }.OrderBy(row => row, StringComparer.Ordinal);
    Require(library.Rows(rows).SequenceEqual(expected), "Each row's reference is read from its key, and a key that names none keeps {}: " + string.Join(", ", library.Rows(rows)));
    using (var connection = PipelineSqlite.OpenRead(library.Path))
    {
      var registry = PeopleRegistry.Read(connection);
      Require(registry.Contacts[anna].Select(reference => reference.Key).SequenceEqual(["contacts:person:person_1", "notes:card:x/1"]) && !registry.Contacts.ContainsKey(bo), "The kept row of an old key links to nothing.");
    }

    var linked = library.Run("people.update", new { contactRef = new { app = "contacts", kind = "person", id = "person_9" } }, new[] { bo }, surface: "person_page");
    Execute(library, "UPDATE intent_changes SET after = '{}' WHERE change_set_id = $id AND field LIKE 'contact:%';", linked.ChangeSetId!);
    var undone = library.Run("undo", new { changeSetId = linked.ChangeSetId });
    Execute(library, "UPDATE intent_changes SET before = '{}' WHERE change_set_id = $id AND field LIKE 'contact:%';", undone.ChangeSetId!);
    library.Run("undo", new { changeSetId = undone.ChangeSetId });
    Require(library.Scalar<string>("SELECT contact_ref FROM person_contacts WHERE contact_key = 'contacts:person:person_9';") == """{"app":"contacts","kind":"person","id":"person_9"}""",
        "A change whose value was {} is put back with the reference read from its key.");

    Execute(library, "UPDATE person_contacts SET contact_ref = 'not a reference' WHERE contact_key = $id;", "notes:card:x/1");
    using (var connection = PipelineSqlite.OpenRead(library.Path))
    {
      Require(PeopleRegistry.Read(connection).Contacts[anna].Select(reference => reference.Key).SequenceEqual(["contacts:person:person_1"]), "A reference that cannot be read is left out; the others are read.");
    }
  }

  private static void FirstTimeSetMeCanBeUndoneAndClearMeTogglesCleanly()
  {
    using var library = new IntentTestLibrary();
    var tjalve = Person(library, "Tjalve Aarflot");

    // Fresh library has no library_settings row for people.me.
    Require(library.Scalar<long>("SELECT COUNT(*) FROM library_settings WHERE key = 'people.me';") == 0, "Fresh DB has no people.me row.");
    var set = library.Run("people.setMe", targets: new[] { tjalve }, surface: "people_page");
    Require(!string.IsNullOrEmpty(set.ChangeSetId), "First-time people.setMe produces a changeSetId.");
    Require(library.Scalar<string>("SELECT value FROM library_settings WHERE key = 'people.me';") == $"\"{tjalve}\"", "people.setMe stores the person id.");

    // Immediate undo from people_page deletes the library_settings row cleanly.
    var undone = library.Run("undo", new { changeSetId = set.ChangeSetId }, surface: "people_page");
    Require(undone.Revert!.Reverted == 1, "Undoing first-time people.setMe reverts one key.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM library_settings WHERE key = 'people.me';") == 0, "Undo removes the people.me row cleanly.");

    // Setting again and clearing via people.clearMe clears the row and can be undone back.
    library.Run("people.setMe", targets: new[] { tjalve }, surface: "person_page");
    var cleared = library.Run("people.clearMe", surface: "person_page");
    Require(!string.IsNullOrEmpty(cleared.ChangeSetId), "people.clearMe produces a changeSetId when people.me was set.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM library_settings WHERE key = 'people.me';") == 0, "people.clearMe removes people.me.");
    var undoClear = library.Run("undo", new { changeSetId = cleared.ChangeSetId }, surface: "person_page");
    Require(undoClear.Revert!.Reverted == 1, "Undoing people.clearMe restores people.me.");
    Require(library.Scalar<string>("SELECT value FROM library_settings WHERE key = 'people.me';") == $"\"{tjalve}\"", "people.me is restored after undoing clearMe.");

    // Clearing when already unset is a no-op with null changeSetId.
    library.Run("people.clearMe", surface: "person_page");
    var noop = library.Run("people.clearMe", surface: "person_page");
    Require(noop.ChangeSetId is null, "people.clearMe when already unset is a no-op.");
  }

  private static string? LinkedTo(IntentTestLibrary library, ContactRef contactRef)
  {
    using var connection = PipelineSqlite.OpenRead(library.Path);
    using var sql = new IntentSqlContext(connection);
    return IntentPeopleCommands.LinkedPerson(sql, contactRef)?.Id;
  }

  private static void Execute(IntentTestLibrary library, string sql, string id)
  {
    using var connection = library.Open();
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.Parameters.AddWithValue("$id", id);
    command.ExecuteNonQuery();
  }

  private static string Person(IntentTestLibrary library, string name) =>
      library.Run("people.create", new { name }, surface: "people_page").Created["personId"]!.GetValue<string>();

  private static void Require(bool condition, string message) => IntentTestSupport.Require(condition, message);
}
