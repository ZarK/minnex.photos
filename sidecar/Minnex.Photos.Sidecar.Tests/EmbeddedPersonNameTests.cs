using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.People;

/// <summary>
/// The person names written in files (05 3.3): which names an evidence document gives, the sweep that
/// reads the documents stored before, and how learning turns them into persons, reference faces and
/// tagged people.
/// </summary>
internal static class EmbeddedPersonNameTests
{
  public static void Run()
  {
    AFileGivesItsFaceRegionsUprightAndItsOtherNames();
    SidecarRegionsWinOverTheFilesOwn();
    RegionsWithoutANameAreKept();
    PetsNamedWithoutABoxFollowAPetRegionOfTheSameImport();
    StoredAndUprightRoundTripEveryOrientation();
    NamesInFilesNameFacesAndTagPeople();
    AnXmpPetRegionPutsThePhotoWithThePet();
    ARegionThatComesToMatchAFaceIsNoLongerUnmatched();
    AUserAnswerOverridesARegion();
    UndoingAnImportTakesOutThePeopleOnlyItsFilesNamed();
    Console.WriteLine("Embedded person name tests passed.");
  }

  /// <summary>
  /// Undoing an import takes out the persons made from names that only its files had, when nothing else holds them:
  /// their creation is undone, so what was done no longer tells of the name, and a later import of a file with the name
  /// makes the person again. A person the user made or changed, or whose name another file has, stays.
  /// </summary>
  private static void UndoingAnImportTakesOutThePeopleOnlyItsFilesNamed()
  {
    using var library = new FaceTestLibrary();
    var anna = library.Person("Anna");
    var kept = LibraryTestRecords.AddFile(library.Path, "job_kept", library.SourceRoot, "kept/IMG_k.jpg", "k");
    var undone = LibraryTestRecords.AddFile(library.Path, "job_undone", library.SourceRoot, "undone/IMG_u.jpg", "u");
    Names(library, kept.RevisionId, "Dora");
    Names(library, undone.RevisionId, "Carl", "Dora", "Erik", "Frida", "Anna");
    library.People.EnsureLoaded();
    Require(PeopleNamed(library) == "Anna:user|Carl:embedded_name|Dora:embedded_name|Erik:embedded_name|Frida:embedded_name", $"The names in the files make their persons: {PeopleNamed(library)}");
    var erik = library.Scalar<string>("SELECT id FROM persons WHERE name = 'Erik';");
    library.Run("people.update", new { born = "1980" }, new[] { erik }, surface: "people_page");

    ImportUndo.Undo(library.Path, "job_undone", () => DateTimeOffset.Parse("2026-10-03T16:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture), new EngineDerivationRequests(library.Path));

    Require(PeopleNamed(library) == "Anna:user|Dora:embedded_name|Erik:embedded_name", $"The persons only the undone file named, and nothing else holds, go; the user's, the changed one and one another file names stay: {PeopleNamed(library)}");
    // What was done, as Activity tells it: a change set another one reverts is left out.
    var sets = library.Intent.ChangesBefore(0, 500)["changeSets"]!.AsArray().Select(set => set!.AsObject()).ToList();
    var reverted = sets.Select(set => set["revertsChangeSetId"]?.GetValue<string>()).OfType<string>().ToHashSet(StringComparer.Ordinal);
    var told = sets
        .Where(set => set["command"]!.GetValue<string>() == "people.create" && !reverted.Contains(set["changeSetId"]!.GetValue<string>()))
        .Select(set => set["label"]!.GetValue<string>())
        .Order(StringComparer.Ordinal);
    Require(string.Join("|", told) == "Anna added|Dora added|Erik added", $"What was done tells only of the persons that are still there: {string.Join("|", told)}");
    Require(library.Scalar<string>("SELECT state FROM persons WHERE id = $id;", ("$id", anna)) == "active", "The user's person stays.");

    // The name comes back with a file that has it.
    var again = LibraryTestRecords.AddFile(library.Path, "job_again", library.SourceRoot, "again/IMG_a.jpg", "a");
    Names(library, again.RevisionId, "Carl");
    library.Reopen().EnsureLoaded();
    Require(library.Scalar<long>("SELECT COUNT(*) FROM persons WHERE name = 'Carl' AND created_by = 'embedded_name' AND state = 'active';") == 1, "A later import of a file with the name makes the person again.");
  }

  /// <summary>Names without a box in the file of a revision, as its extraction keeps them.</summary>
  private static void Names(FaceTestLibrary library, string revisionId, params string[] names)
  {
    using var connection = library.Open();
    using var command = connection.CreateCommand();
    EmbeddedPersonNames.Replace(command, revisionId, names.Select(name => new EmbeddedPersonName(name, EmbeddedPersonNames.PersonInImageTag, null)).ToArray());
  }

  /// <summary>The active persons by name, with who made each.</summary>
  private static string PeopleNamed(FaceTestLibrary library) =>
      string.Join("|", library.Rows("SELECT name || ':' || created_by FROM persons WHERE state = 'active' ORDER BY name;"));

  private static void AFileGivesItsFaceRegionsUprightAndItsOtherNames()
  {
    var names = EmbeddedPersonNames.Of(Evidence(
        new Dictionary<string, object?>
        {
          ["IFD0:Orientation"] = 6,
          ["XMP-mwg-rs:RegionName"] = new[] { "Anna", "Rex", " ", "Carl", "Dora" },
          ["XMP-mwg-rs:RegionType"] = new[] { "Face", "Pet", "Face", "Face", "Face" },
          ["XMP-mwg-rs:RegionAreaUnit"] = new[] { "normalized", "normalized", "normalized", "normalized", "normalized" },
          ["XMP-mwg-rs:RegionAreaX"] = new object[] { 0.2, 0.5, 0.5, 0.0, "0.600000000000000001" },
          ["XMP-mwg-rs:RegionAreaY"] = new object[] { 0.3, 0.5, 0.5, 1.0, 0.5 },
          ["XMP-mwg-rs:RegionAreaW"] = new object[] { 0.1, 0.2, 0.2, 0.0, 0.1 },
          ["XMP-mwg-rs:RegionAreaH"] = new object[] { 0.2, 0.2, 0.2, 0.0, 0.1 },
          ["XMP-iptcExt:PersonInImage"] = new[] { "anna", "Eve" },
          ["XMP-MP:RegionPersonDisplayName"] = "Carl",
        }));
    Require(string.Join(";", names.Select(Describe)) == "Anna|file|0.700,0.200,0.200,0.100;Rex|file:pet|0.500,0.500,0.200,0.200;|file|0.500,0.500,0.200,0.200;Dora|file|0.500,0.600,0.100,0.100;Carl|XMP-MP:RegionPersonDisplayName;Eve|XMP-iptcExt:PersonInImage",
        $"Face and pet regions with a positive box count (including unnamed ones), turned upright by the orientation (6: a quarter clockwise); empty boxes do not; other names follow once each: {string.Join(";", names.Select(Describe))}");
    var nonPeople = EmbeddedPersonNames.Of(Evidence(
        new Dictionary<string, object?>
        {
          ["XMP-mwg-rs:RegionName"] = new[] { "Center", "Code" },
          ["XMP-mwg-rs:RegionType"] = new[] { "Focus", "BarCode" },
          ["XMP-mwg-rs:RegionAreaUnit"] = new[] { "normalized", "normalized" },
          ["XMP-mwg-rs:RegionAreaX"] = new object[] { 0.5, 0.5 },
          ["XMP-mwg-rs:RegionAreaY"] = new object[] { 0.5, 0.5 },
          ["XMP-mwg-rs:RegionAreaW"] = new object[] { 0.2, 0.2 },
          ["XMP-mwg-rs:RegionAreaH"] = new object[] { 0.2, 0.2 },
        }));
    Require(nonPeople.Count == 0, "Focus and BarCode regions count for nothing.");
    Require(EmbeddedPersonNames.Of("""{"media":{"exiftool":{"IFD0:Make":"Canon"}}}""").Count == 0, "A document without names gives none.");
  }

  private static void SidecarRegionsWinOverTheFilesOwn()
  {
    var file = new Dictionary<string, object?>
    {
      ["XMP-mwg-rs:RegionName"] = "Anna",
      ["XMP-mwg-rs:RegionAreaX"] = 0.5,
      ["XMP-mwg-rs:RegionAreaY"] = 0.5,
      ["XMP-mwg-rs:RegionAreaW"] = 0.2,
      ["XMP-mwg-rs:RegionAreaH"] = 0.3,
    };
    var sidecar = new Dictionary<string, object?>
    {
      ["XMP-mwg-rs:RegionName"] = "Ben",
      ["XMP-mwg-rs:RegionType"] = "Face",
      ["XMP-mwg-rs:RegionAreaX"] = 0.52,
      ["XMP-mwg-rs:RegionAreaY"] = 0.5,
      ["XMP-mwg-rs:RegionAreaW"] = 0.18,
      ["XMP-mwg-rs:RegionAreaH"] = 0.25,
    };
    var takeout = new Dictionary<string, object?> { ["people"] = new[] { new { name = "Finn" } } };
    var names = EmbeddedPersonNames.Of(Evidence(file, ("xmp", sidecar), ("takeout_json", takeout)));
    Require(string.Join(";", names.Select(Describe)) == "Ben|xmp_sidecar|0.520,0.500,0.180,0.250;Finn|takeout:people.name",
        $"When the XMP sidecar has face regions they are used, not the file's; the people of a Takeout sidecar are names without a box: {string.Join(";", names.Select(Describe))}");

    var empty = new Dictionary<string, object?>
    {
      ["XMP-mwg-rs:RegionName"] = "",
      ["XMP-mwg-rs:RegionAreaX"] = 0.0,
      ["XMP-mwg-rs:RegionAreaY"] = 1.0,
      ["XMP-mwg-rs:RegionAreaW"] = 0.0,
      ["XMP-mwg-rs:RegionAreaH"] = 0.0,
    };
    names = EmbeddedPersonNames.Of(Evidence(file, ("xmp", empty)));
    Require(string.Join(";", names.Select(Describe)) == "Anna|file|0.500,0.500,0.200,0.300", "A sidecar whose regions all lack a name or a box leaves the file's regions in use.");
  }

  private static void RegionsWithoutANameAreKept()
  {
    var parsed = EmbeddedPersonNames.Of(Evidence(
        new Dictionary<string, object?>
        {
          ["XMP-mwg-rs:RegionName"] = "Kari Nordmann",
          ["XMP-mwg-rs:RegionType"] = new[] { "Face", "Face", "Pet", "Focus" },
          ["XMP-mwg-rs:RegionAreaUnit"] = new[] { "normalized", "normalized", "normalized", "normalized" },
          ["XMP-mwg-rs:RegionAreaX"] = new object[] { 0.25, 0.55, 0.75, 0.50 },
          ["XMP-mwg-rs:RegionAreaY"] = new object[] { 0.30, 0.40, 0.65, 0.50 },
          ["XMP-mwg-rs:RegionAreaW"] = new object[] { 0.15, 0.12, 0.20, 0.10 },
          ["XMP-mwg-rs:RegionAreaH"] = new object[] { 0.20, 0.18, 0.22, 0.10 },
        }));
    Require(string.Join(";", parsed.Select(Describe)) == "Kari Nordmann|file|0.250,0.300,0.150,0.200;|file|0.550,0.400,0.120,0.180;|file:pet|0.750,0.650,0.200,0.220",
        $"Named first then unnamed Face and Pet regions kept; unnamed Focus region skipped: {string.Join(";", parsed.Select(Describe))}");
    Require(parsed[0].Name == "Kari Nordmann" && parsed[1].Name is null && parsed[2].Name is null, "Unnamed regions carry Name null.");

    using var library = new FaceTestLibrary();
    var item = library.AddItem("unnamed-regions", "2020-05-01T10:00:00");
    var revision = library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", item));
    using (var connection = library.Open())
    {
      using var command = connection.CreateCommand();
      EmbeddedPersonNames.Replace(command, revision, parsed);
      var nullCount = library.Scalar<long>("SELECT COUNT(*) FROM file_person_names WHERE revision_id = $rev AND name IS NULL;", ("$rev", revision));
      Require(nullCount == 2, $"Replace stores both unnamed regions with name NULL: {nullCount}");

      var read = EmbeddedPersonNames.ReadItems(connection);
      Require(read.TryGetValue(item, out var itemNames) && itemNames.Regions.Count == 1 && itemNames.Regions[0].Name == "Kari Nordmann" && itemNames.Tagged.Count == 0,
          $"ReadItems returns Kari Nordmann only and skips unnamed rows: {string.Join(";", read.GetValueOrDefault(item)?.Regions.Select(Describe) ?? [])}");
    }
  }

  private static void PetsNamedWithoutABoxFollowAPetRegionOfTheSameImport()
  {
    var items = new Dictionary<string, EmbeddedItemNames>(StringComparer.Ordinal)
    {
      ["item_1"] = new([new EmbeddedPersonName("Nora", EmbeddedPersonNames.FilePetSource, new FaceBox(0.5, 0.5, 0.2, 0.2))], []),
      ["item_2"] = new([], ["Nora", "Ola"]),
    };
    var empty = new Dictionary<string, string>(StringComparer.Ordinal);
    var unknown = EmbeddedPersonNames.Unknown(items.Values, empty);
    var unknownPets = EmbeddedPersonNames.UnknownPets(items.Values, empty);
    Require(unknown.SequenceEqual(["Ola"]), $"Ola without a pet region stays in Unknown; Nora carried by a pet region does not: {string.Join(",", unknown)}");
    Require(unknownPets.SequenceEqual(["Nora"]), $"Nora carried by a pet region is in UnknownPets: {string.Join(",", unknownPets)}");

    var byName = new Dictionary<string, string>(StringComparer.Ordinal)
    {
      [EmbeddedPersonNames.Key("Nora")] = "pet_nora",
      [EmbeddedPersonNames.Key("Ola")] = "person_ola",
    };
    var petItems = EmbeddedPersonNames.PetItems(items, byName, id => id == "pet_nora");
    Require(petItems.TryGetValue("pet_nora", out var noraItems) && noraItems.Order(StringComparer.Ordinal).SequenceEqual(["item_1", "item_2"]),
        $"PetItems puts both the pet-region photo and the boxless PersonInImage photo with Nora: {string.Join(",", noraItems ?? [])}");
  }

  private static void StoredAndUprightRoundTripEveryOrientation()
  {
    var box = new FaceBox(0.23, 0.67, 0.14, 0.29);
    for (var orientation = 1; orientation <= 8; orientation++)
    {
      var roundTrip1 = EmbeddedPersonNames.Stored(EmbeddedPersonNames.Upright(box, orientation), orientation);
      var roundTrip2 = EmbeddedPersonNames.Upright(EmbeddedPersonNames.Stored(box, orientation), orientation);
      Require(SameBox(roundTrip1, box, 1e-12) && SameBox(roundTrip2, box, 1e-12),
          $"Orientation {orientation} round-trips Stored(Upright(box)) and Upright(Stored(box)): {roundTrip1}, {roundTrip2}");
    }

    var oriented6 = EmbeddedPersonNames.Stored(new FaceBox(0.8, 0.3, 0.1, 0.2), 6);
    Require(SameBox(oriented6, new FaceBox(0.3, 0.2, 0.2, 0.1), 1e-12),
        $"Orientation 6 upright (0.8, 0.3, 0.1, 0.2) gives stored (0.3, 0.2, 0.2, 0.1): {oriented6}");
  }

  private static bool SameBox(FaceBox a, FaceBox b, double tolerance) =>
      Math.Abs(a.CenterX - b.CenterX) <= tolerance
      && Math.Abs(a.CenterY - b.CenterY) <= tolerance
      && Math.Abs(a.Width - b.Width) <= tolerance
      && Math.Abs(a.Height - b.Height) <= tolerance;

  private static void NamesInFilesNameFacesAndTagPeople()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(41);
    var anna = library.Person("Anna");
    var bea = library.Person("Bea");
    library.Run("people.update", new { alsoCalled = new[] { "Annie" } }, new[] { bea });

    var named = library.AddItem("named", "2020-05-01T10:00:00");
    var face = library.AddFace(named, faces.Face("anna"), x: 0.5, y: 0.4, w: 0.2, h: 0.25);
    var stranger = library.AddFace(named, faces.Face("stranger"), x: 0.15, y: 0.4, w: 0.1, h: 0.12);
    AddEvidence(library, named, Region("ANNA", 0.51, 0.41, 0.19, 0.24), Region("Rex", 0.15, 0.4, 0.1, 0.12, type: "Pet"));

    var tagged = library.AddItem("tagged", "2020-06-01T10:00:00");
    var unnamed = library.AddFace(tagged, faces.Face("bea"));
    AddEvidence(library, tagged, Tag("XMP-iptcExt:PersonInImage", "annie"));

    var carlBox = library.AddItem("carlbox", "2020-07-01T10:00:00");
    AddEvidence(library, carlBox, Region("Carl", 0.5, 0.5, 0.2, 0.2));
    var carlTag = library.AddItem("carltag", "2020-08-01T10:00:00");
    var carlFace = library.AddFace(carlTag, faces.Face("carl"));
    AddEvidence(library, carlTag, Tag("XMP-MP:RegionPersonDisplayName", "carl"));

    // Evidence stored before names were kept: the sweep reads it.
    library.Execute("UPDATE file_person_name_sweep SET after_rowid = 0, done = 0;");
    library.People.RunPending();
    Require(library.Scalar<long>("SELECT done FROM file_person_name_sweep;") == 1, "The sweep reads every stored document.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM file_person_names;") == 5, "The sweep keeps the names of each revision: two regions for named (person and pet), one region for carlbox, and one name without a box each for two more.");
    library.Sweep(named, tagged, carlBox, carlTag);

    Require(library.Rows("SELECT id FROM persons WHERE lower(name) = 'anna';").SequenceEqual(new[] { anna }), "A name resolves to the person of that name, ignoring letter case; no second Anna is made.");
    var carl = library.Rows("SELECT id || '|' || created_by || '|' || state FROM persons WHERE lower(name) = 'carl';");
    Require(carl.Count == 1 && carl[0].EndsWith("|embedded_name|active", StringComparison.Ordinal), $"A name nobody has makes one person, created from the files: {string.Join(", ", carl)}");
    var carlId = carl[0].Split('|')[0];
    Require(library.Scalar<long>("SELECT COUNT(*) FROM persons WHERE lower(name) = 'rex' AND kind IS NULL;") == 0, "A pet region makes no person.");
    var rex = library.Rows("SELECT id || '|' || kind || '|' || created_by || '|' || state FROM persons WHERE lower(name) = 'rex';");
    Require(rex.Count == 1 && rex[0].EndsWith("|pet|embedded_name|active", StringComparison.Ordinal), $"An XMP pet region makes one pet, created from the files: {string.Join(", ", rex)}");
    var rexId = rex[0].Split('|')[0];
    Require(library.Scalar<long>("SELECT COUNT(*) FROM pet_photo_members WHERE pet_id = $pet AND minnex_item_id = $item;", ("$pet", rexId), ("$item", named)) == 1, "The photo with the XMP pet region is with the pet.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM persons WHERE lower(name) = 'annie';") == 0, "A name that is another name of a person resolves to that person.");

    Require(library.Scalar<string>("SELECT owner_person_id || '|' || owner_by FROM face_people WHERE face_id = $id;", ("$id", face)) == $"{anna}|metadata", "The region names the face it overlaps.");
    Require(library.Scalar<string>("SELECT owner_person_id FROM face_people WHERE face_id = $id;", ("$id", stranger)) is null, "A person face under a pet region stays unnamed.");
    Require(library.Scalar<long>("SELECT reference_count FROM person_faces WHERE person_id = $id;", ("$id", anna)) == 1, "A face a region names is a reference face.");
    var expectedNamed = new[] { $"{anna}:1:0", $"{rexId}:0:1" }.Order(StringComparer.Ordinal).ToArray();
    Require(ItemPeople(library, named).SequenceEqual(expectedNamed), $"The named face puts Anna in the photo matched and Rex unmatched: {string.Join("|", ItemPeople(library, named))}");
    Require(ItemPeople(library, tagged).SequenceEqual(new[] { $"{bea}:0:0" }), "A name without a box tags its person on the photo.");
    Require(library.Scalar<string>("SELECT owner_person_id FROM face_people WHERE face_id = $id;", ("$id", unnamed)) is null, "A tag names no face.");
    Require(ItemPeople(library, carlBox).SequenceEqual(new[] { $"{carlId}:1:1" }), "A region over no detected face puts its person in the photo as unmatched.");
    Require(ItemPeople(library, carlTag).SequenceEqual(new[] { $"{carlId}:0:0" }), "The same unknown name in another photo, in other letter case, is the same person.");
    Require(library.Scalar<string>("SELECT owner_person_id FROM face_people WHERE face_id = $id;", ("$id", carlFace)) is null, "A tagged photo leaves its face unnamed.");

    // The person made from the files keeps the name after the user renames them: no second person is made.
    library.Run("people.update", new { name = "Karl" }, new[] { carlId });
    library.Reopen();
    library.Sweep(named, tagged, carlBox, carlTag);
    Require(library.Scalar<long>("SELECT COUNT(*) FROM persons WHERE created_by = 'embedded_name' AND kind IS NULL;") == 1, "A renamed person made from the files still stands for the name in the files.");
    Require(ItemPeople(library, carlTag).SequenceEqual(new[] { $"{carlId}:0:0" }), "The renamed person is still tagged on the photo.");
  }

  private static void AnXmpPetRegionPutsThePhotoWithThePet()
  {
    using var library = new FaceTestLibrary();
    var animals = new SyntheticFaces(43, FaceLearningSet.AnimalDimensions);
    var item = library.AddItem("petxmp", "2020-09-01T10:00:00");
    var revision = library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", item));
    var fileOutput = new Dictionary<string, object?>
    {
      ["XMP-mwg-rs:RegionName"] = "Rex",
      ["XMP-mwg-rs:RegionType"] = "Pet",
      ["XMP-mwg-rs:RegionAreaUnit"] = "normalized",
      ["XMP-mwg-rs:RegionAreaX"] = 0.2,
      ["XMP-mwg-rs:RegionAreaY"] = 0.2,
      ["XMP-mwg-rs:RegionAreaW"] = 0.1,
      ["XMP-mwg-rs:RegionAreaH"] = 0.1,
    };
    var sidecarOutput = new Dictionary<string, object?>
    {
      ["XMP-mwg-rs:RegionName"] = "Rex",
      ["XMP-mwg-rs:RegionType"] = "Pet",
      ["XMP-mwg-rs:RegionAreaUnit"] = "normalized",
      ["XMP-mwg-rs:RegionAreaX"] = 0.6,
      ["XMP-mwg-rs:RegionAreaY"] = 0.5,
      ["XMP-mwg-rs:RegionAreaW"] = 0.2,
      ["XMP-mwg-rs:RegionAreaH"] = 0.2,
    };
    using (var connection = library.Open())
    using (var command = connection.CreateCommand())
    {
      MetadataEvidenceStore.Upsert(command, revision, "job_test", "2026-09-30T10:00:00Z", Evidence(fileOutput, ("xmp", sidecarOutput)));
    }

    var matchedItem = library.AddItem("petmatched", "2020-09-02T10:00:00");
    var dogFace = library.AddAnimalFace(matchedItem, "dog", animals.Face("rex"), x: 0.6, y: 0.5, w: 0.2, h: 0.2);
    AddEvidence(library, matchedItem, Region("Rex", 0.6, 0.5, 0.2, 0.2, type: "Pet"));

    library.Execute("UPDATE file_person_name_sweep SET after_rowid = 0, done = 0;");
    library.People.RunPending();
    library.Sweep(item, matchedItem);

    Require(library.Scalar<string>("SELECT source FROM file_person_names WHERE revision_id = $rev;", ("$rev", revision)) == EmbeddedPersonNames.XmpSidecarPetSource, "The sidecar's pet region wins over the file's own.");
    var rexRows = library.Rows("SELECT id FROM persons WHERE name = 'Rex' AND kind = 'pet' AND state = 'active';");
    Require(rexRows.Count == 1, $"One active pet Rex is created: {string.Join(",", rexRows)}");
    var rexId = rexRows[0];
    Require(ItemPeople(library, item).SequenceEqual(new[] { $"{rexId}:0:1" }), $"An unmatched XMP pet region marks unmatched_region = 1: {string.Join("|", ItemPeople(library, item))}");
    Require(ItemPeople(library, matchedItem).SequenceEqual(new[] { $"{rexId}:1:0" }), $"An XMP pet region matching a detected animal face has unmatched_region = 0: {string.Join("|", ItemPeople(library, matchedItem))}");
    Require(library.Scalar<string>("SELECT owner_person_id || '|' || owner_by FROM face_people WHERE face_id = $id;", ("$id", dogFace)) == $"{rexId}|metadata", "The matched animal face is owned by Rex from metadata.");

    var queries = new PeopleQueries(library.Path, library.People);
    var unmatchedEntry = queries.FacesOfItem(item)!["people"]!.AsArray().Single()!.AsObject();
    Require(unmatchedEntry["personId"]!.GetValue<string>() == rexId && !unmatchedEntry["faced"]!.GetValue<bool>() && unmatchedEntry["unmatchedRegion"]!.GetValue<bool>(),
        $"FacesOfItem reports unmatchedRegion true for unmatched pet region: {unmatchedEntry.ToJsonString()}");
    var matchedEntry = queries.FacesOfItem(matchedItem)!["people"]!.AsArray().Single()!.AsObject();
    Require(matchedEntry["personId"]!.GetValue<string>() == rexId && matchedEntry["faced"]!.GetValue<bool>() && !matchedEntry["unmatchedRegion"]!.GetValue<bool>(),
        $"FacesOfItem reports unmatchedRegion false for matched pet region: {matchedEntry.ToJsonString()}");

    // Removing the photo from the pet keeps it out on a subsequent sweep.
    library.Run("pets.removePhotos", new { petId = rexId }, new[] { item }, surface: "person_page");
    library.Reopen();
    library.Sweep(item, matchedItem);
    Require(library.Scalar<long>("SELECT COUNT(*) FROM pet_photo_members WHERE pet_id = $pet AND minnex_item_id = $item;", ("$pet", rexId), ("$item", item)) == 0,
        "A photo removed from a pet stays removed on a new sweep.");
    Require(ItemPeople(library, item).Count == 0, "Removing the photo from the pet clears its unmatched row from item_people.");
  }

  private static void ARegionThatComesToMatchAFaceIsNoLongerUnmatched()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(44);
    var carlBox = library.AddItem("carlbox", "2020-07-01T10:00:00");
    AddEvidence(library, carlBox, Region("Carl", 0.5, 0.5, 0.2, 0.2));

    library.Execute("UPDATE file_person_name_sweep SET after_rowid = 0, done = 0;");
    library.People.RunPending();
    library.Sweep(carlBox);
    var carlId = library.Scalar<string>("SELECT id FROM persons WHERE name = 'Carl';");
    Require(ItemPeople(library, carlBox).SequenceEqual(new[] { $"{carlId}:1:1" }), "Before detection, Carl's region is marked unmatched.");

    var queries = new PeopleQueries(library.Path, library.People);
    var before = queries.FacesOfItem(carlBox)!["people"]!.AsArray().Single()!.AsObject();
    Require(before["personId"]!.GetValue<string>() == carlId && before["faced"]!.GetValue<bool>() && before["unmatchedRegion"]!.GetValue<bool>(),
        $"FacesOfItem reports unmatchedRegion true before detection: {before.ToJsonString()}");

    var face = library.AddFace(carlBox, faces.Face("carl"), x: 0.5, y: 0.5, w: 0.2, h: 0.2);
    library.Sweep(carlBox);
    Require(ItemPeople(library, carlBox).SequenceEqual(new[] { $"{carlId}:1:0" }), "Once a detected face overlaps the region, unmatched_region clears to 0.");
    Require(library.Scalar<string>("SELECT owner_person_id || '|' || owner_by FROM face_people WHERE face_id = $id;", ("$id", face)) == $"{carlId}|metadata",
        "The detected face is named Carl from the metadata.");
    var after = queries.FacesOfItem(carlBox)!["people"]!.AsArray().Single()!.AsObject();
    Require(after["personId"]!.GetValue<string>() == carlId && after["faced"]!.GetValue<bool>() && !after["unmatchedRegion"]!.GetValue<bool>(),
        $"FacesOfItem reports unmatchedRegion false after detection: {after.ToJsonString()}");
  }

  private static void AUserAnswerOverridesARegion()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(42);
    var anna = library.Person("Anna");
    var item = library.AddItem("named", "2020-05-01T10:00:00");
    var face = library.AddFace(item, faces.Face("ben"), x: 0.5, y: 0.4, w: 0.2, h: 0.25);
    using (var connection = library.Open())
    using (var command = connection.CreateCommand())
    {
      var revision = library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", item));
      EmbeddedPersonNames.Replace(command, revision, new[] { new EmbeddedPersonName("Anna", EmbeddedPersonNames.FileSource, new FaceBox(0.5, 0.4, 0.2, 0.25)) });
    }

    library.Sweep(item);
    Require(library.Scalar<string>("SELECT owner_by FROM face_people WHERE face_id = $id;", ("$id", face)) == "metadata", "The region names the face before the user answers.");

    var ben = library.Person("Ben");
    library.Run("faces.assign", new { personId = ben }, new[] { face });
    library.People.RunPending();
    Require(library.Scalar<string>("SELECT owner_person_id || '|' || owner_by FROM face_people WHERE face_id = $id;", ("$id", face)) == $"{ben}|user", "The user's answer wins over the region.");
    Require(ItemPeople(library, item).SequenceEqual(new[] { $"{ben}:1:0" }), "The contradicted region leaves the photo, and its person with it when it was their only region there.");
    Require(library.Scalar<long>("SELECT COALESCE(SUM(reference_count), 0) FROM person_faces WHERE person_id = $id;", ("$id", anna)) == 0, "The region's person keeps no reference face from it.");
  }

  private static (string Tag, object? Value)[] Region(string name, double x, double y, double w, double h, string type = "Face") => new (string, object?)[]
  {
    ("XMP-mwg-rs:RegionName", name),
    ("XMP-mwg-rs:RegionType", type),
    ("XMP-mwg-rs:RegionAreaX", x),
    ("XMP-mwg-rs:RegionAreaY", y),
    ("XMP-mwg-rs:RegionAreaW", w),
    ("XMP-mwg-rs:RegionAreaH", h),
  };

  private static (string Tag, object? Value)[] Tag(string tag, object value) => new (string, object?)[] { (tag, value) };

  /// <summary>Stores an evidence document for the revision a minnex item shows, with the tags given as the file's (one list per tag).</summary>
  private static void AddEvidence(FaceTestLibrary library, string minnexItemId, params (string Tag, object? Value)[][] groups)
  {
    var output = new Dictionary<string, List<object?>>(StringComparer.Ordinal);
    foreach (var (tag, value) in groups.SelectMany(group => group))
    {
      if (!output.TryGetValue(tag, out var list))
      {
        list = new List<object?>();
        output[tag] = list;
      }

      list.Add(value);
    }

    var revision = library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", minnexItemId));
    using var connection = library.Open();
    using var command = connection.CreateCommand();
    MetadataEvidenceStore.Upsert(command, revision, "job_test", "2026-09-30T10:00:00Z", Evidence(output.ToDictionary(entry => entry.Key, entry => (object?)entry.Value)));
  }

  private static string Evidence(Dictionary<string, object?> exiftool, params (string Type, Dictionary<string, object?> Output)[] sidecars) =>
      JsonSerializer.Serialize(new
      {
        media = new { exiftool },
        sidecars = sidecars.Select(sidecar => new { name = "IMG.xmp", type = sidecar.Type, form = "full_filename", status = "read", reader = "exiftool", output = sidecar.Output }).ToArray(),
      });

  private static IReadOnlyList<string> ItemPeople(FaceTestLibrary library, string minnexItemId) =>
      library.Rows("SELECT person_id || ':' || faced || ':' || unmatched_region FROM item_people WHERE minnex_item_id = $id ORDER BY person_id;", ("$id", minnexItemId));

  private static string Describe(EmbeddedPersonName name) =>
      name.Box is { } box
          ? string.Create(CultureInfo.InvariantCulture, $"{name.Name}|{name.Source}|{box.CenterX:0.000},{box.CenterY:0.000},{box.Width:0.000},{box.Height:0.000}")
          : $"{name.Name}|{name.Source}";

  private static void Require(bool condition, string message) => FaceStageTests.Require(condition, message);
}
