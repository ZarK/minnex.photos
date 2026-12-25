using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;
using Microsoft.Data.Sqlite;

/// <summary>
/// Pets: persons of the pet kind with a species, whose photos the user puts with them; a pet never takes a person's face
/// (its animal faces are <see cref="AnimalLearningTests"/>), and a person can be switched to a pet and back.
/// </summary>
internal static partial class PetTests
{
  public static void Run()
  {
    SpeciesAreNormalisedAndNamedByTags();
    PetsAreCreatedAndChangedAsPersons();
    ANewPetNeverTakesAFaceAndNoPersonIsOfferedForIt();
    NamingAPetChangesNoFieldOfThePet();
    SwitchingAPersonToAPetKeepsTheirPhotos();
    PetPhotosAreAddedTakenOutAndFollowMerges();
    SpeciesFollowTheTagsOfEachReading();
    ThePetFilterHoldsPhotosUnderTheirSpecies();
    ThePetFilterLosesTheValuesNoPetHas();
    OnlyAPersonIsAPetsOwner();
    SpeciesOfPhotosReadBeforeAreFilledFromTheirStoredTags();
    AHiddenPetsPhotosAreKeptOutWhereverAPhotoIsDrawn();
    APetsCoverAndCountsFollowWhatTheLibraryDraws();
    CountsStopAtAThousand();
    APetsNameNeverTakesAPersonsName();
    APetRegionAndBoxlessNameMakeOnePetAndUnnamedRegionsMakeNone();
    APetIsNeverTheUserNorAtAHome();
    WhatWasSaidOfAPetsPhotoGoesWithItsMergesAndSplits();
    ALibraryFromBeforePetsGainsThem();
    FacesFoundAfterTheAnimalsAskForTheAnimalsAgain();
    PetPhotosAndFilePersonNamesTriggerPetDetectionAndNeverLoop();
    AnAnimalsHeadIsNoPersonsFace();
    ApplePetRegionMatchesFullBodyAnimalBoxByContainment();
    NestedAnimalFacesCollapseIntoEnclosingBodyAndKeepIntent();
    PetDetectionWatchRunsOnTimeProvider();
    Console.WriteLine("Pet tests passed.");
  }

  private static void SpeciesAreNormalisedAndNamedByTags()
  {
    Require(PetSpecies.Normalise(" Dogs ") == "dog" && PetSpecies.Normalise("CAT") == "cat" && PetSpecies.Normalise("Kitten") == "cat", "A word of the short list, in plural or a tag word, is the species.");
    Require(PetSpecies.Normalise("Guinea  Pig") == "guinea pig" && PetSpecies.Normalise("  ") is null && PetSpecies.Normalise(null) is null, "Another word is kept in lower case; none is none.");
    Require(PetSpecies.OfLabels(["Puppy", "Dog", "Fjord", "Kitten", null]).SequenceEqual(["cat", "dog"]), "The tags name each species once.");
    Require(PetSpecies.Label("cat") == "Cat" && PetSpecies.Label(null) == "Pet" && PetSpecies.HasTags("dog") && !PetSpecies.HasTags("other") && !PetSpecies.HasTags("hamster"), "Species have words, and only the listed ones have tags.");
  }

  private static void PetsAreCreatedAndChangedAsPersons()
  {
    using var library = new IntentTestLibrary();
    library.Fails("pets.create", new { name = " " }, null, "payload.name");
    var created = library.Run("pets.create", new { name = "Rex", species = "Dogs" }, surface: "people_page");
    var rex = created.Created["personId"]!.GetValue<string>();
    Require(library.Scalar<string>("SELECT name || '|' || state || '|' || kind || '|' || species || '|' || created_by FROM persons WHERE id = $id;", ("$id", rex)) == "Rex|active|pet|dog|user", "A pet is a person row of the pet kind, with its species from the short list.");

    // A pet's page is the person page and its faces are named where people's are: the pet page and the pet review are gone.
    library.Fails("people.update", new { species = "Hamster" }, new[] { rex }, "surface", "pet_page");
    library.Fails("people.update", new { species = "Hamster" }, new[] { rex }, "surface", "pet_review");
    library.Run("people.update", new { species = "Hamster", born = "2019-04-01", died = "2025-02-01" }, new[] { rex }, surface: "person_page");
    Require(library.Scalar<string>("SELECT species || '|' || born || '|' || died FROM persons WHERE id = $id;", ("$id", rex)) == "hamster|2019-04-01|2025-02-01", "A pet keeps a species of its own words, a birthday and a memorial day.");

    var anna = library.Run("people.create", new { name = "Anna" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    library.Fails("people.update", new { species = "dog" }, new[] { anna }, "payload.species");
    library.Fails("people.update", new { coverMinnexItemId = (string?)null }, new[] { anna }, "payload.coverMinnexItemId");
    library.Fails("people.setMe", null, new[] { rex }, "targets[0]");
    library.Fails("people.merge", new { intoPersonId = anna }, new[] { rex }, "payload.intoPersonId");
    library.Fails("pets.addPhotos", new { petId = anna }, new[] { library.AddItem() }, "payload.petId");

    var photo = library.AddItem();
    library.Run("pets.addPhotos", new { petId = rex }, new[] { photo }, surface: "person_page");
    library.Fails("people.update", new { coverMinnexItemId = library.AddItem() }, new[] { rex }, "payload.coverMinnexItemId", "person_page");
    library.Run("people.update", new { coverMinnexItemId = photo }, new[] { rex }, surface: "person_page");
    Require(library.Scalar<string>("SELECT cover_minnex_item_id FROM persons WHERE id = $id;", ("$id", rex)) == photo, "A pet's cover is one of its photos.");
    library.Fails("people.remove", null, new[] { rex }, "targets[0]");

    var hide = library.Run("setPersonHidden", new { hidden = true }, new[] { rex }, surface: "person_page");
    Require(library.Scalar<long>("SELECT hidden FROM persons WHERE id = $id;", ("$id", rex)) == 1 && hide.Derivations.Contains("leaves:pet"), "A pet is hidden as a person is, and the pet filter follows.");
    var undo = library.Run("undo", new { changeSetId = created.ChangeSetId }, surface: "person_page");
    Require(undo.Revert!.Reverted > 0, "The creation of a pet is undone like any other.");
  }

  private static void ANewPetNeverTakesAFaceAndNoPersonIsOfferedForIt()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(31);
    var rex = library.Run("pets.create", new { name = "Rex", species = "dog" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var anna = library.Person("Anna");
    var items = new List<string>();
    var annaFaces = new List<string>();
    for (var index = 0; index < 4; index++)
    {
      var item = library.AddItem($"a{index}", $"2020-0{index + 1}-10T10:00:00");
      items.Add(item);
      annaFaces.Add(library.AddFace(item, faces.Face("anna")));
    }

    var stranger = library.AddFace(library.AddItem("s", "2020-06-01T10:00:00"), faces.Face("stranger"));
    library.Fails("faces.assign", new { personId = rex }, new[] { annaFaces[0] }, "payload.personId");
    library.Fails("faces.draw", new { personId = rex, box = new[] { 0.5, 0.5, 0.2, 0.2 } }, new[] { items[0] }, "payload.personId");
    library.Fails("faces.takeAway", new { personId = anna, toPersonId = rex }, new[] { annaFaces[0] }, "payload.toPersonId");
    library.Run("faces.assign", new { personId = anna }, annaFaces.ToArray());
    library.Sweep(items.ToArray());

    var listed = library.Queries.List(null, false, false, 0, 50)["people"]!.AsArray().Select(person => person!["id"]!.GetValue<string>()).ToArray();
    Require(listed.Contains(anna) && !listed.Contains(rex), "The People list holds the person and never the pet.");
    var offered = library.Queries.Candidates(new[] { stranger }, null, null, photoFace: false)["candidates"]!.AsArray();
    Require(offered.All(candidate => candidate!["personId"]!.GetValue<string>() != rex), "No face is ever offered a pet's name.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_people WHERE person_id = $id;", ("$id", rex)) == 0 && library.Scalar<long>("SELECT COUNT(*) FROM face_people WHERE owner_person_id = $id OR suggestion_person_id = $id;", ("$id", rex)) == 0, "A pet owns no face, is suggested for none and is in no photo by a face.");
  }

  /// <summary>
  /// A pet with no species named on a dog's face and a cat's face in one command: both faces are named, the pet keeps no
  /// species and the change set changes no field of the pet; one undo takes both names back.
  /// </summary>
  private static void NamingAPetChangesNoFieldOfThePet()
  {
    using var library = new FaceTestLibrary();
    var animals = new SyntheticFaces(166, Minnex.Photos.Sidecar.People.FaceLearningSet.AnimalDimensions);
    var milo = library.Run("pets.create", new { name = "Milo" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var item = library.AddItem("both", "2021-05-01T10:00:00");
    var dog = library.AddAnimalFace(item, "dog", animals.Face("dog"), x: 0.3);
    var cat = library.AddAnimalFace(item, "cat", animals.Face("cat"), x: 0.7);
    library.Sweep(item);
    var named = library.Run("faces.assign", new { personId = milo }, new[] { dog, cat });
    string? Answer(string face) => library.Scalar<string?>("SELECT person_id FROM face_answers WHERE face_id = $id AND answer = 'person';", ("$id", face));
    Require(Answer(dog) == milo && Answer(cat) == milo, "A pet with no species is named on a dog's face and a cat's face.");
    Require(library.Scalar<string?>("SELECT species FROM persons WHERE id = $id;", ("$id", milo)) is null, "Naming gives the pet no species.");
    var fields = library.Rows("SELECT DISTINCT target_kind || ':' || field FROM intent_changes WHERE change_set_id = $set ORDER BY 1;", ("$set", named.ChangeSetId));
    Require(fields.All(field => !field.StartsWith("person:", StringComparison.Ordinal)), $"The change set changes no field of the pet ({string.Join(", ", fields)}).");
    library.Run("undo", new { changeSetId = named.ChangeSetId });
    Require(Answer(dog) is null && Answer(cat) is null, "One undo takes both names back.");
  }

  private static void SwitchingAPersonToAPetKeepsTheirPhotos()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(32);
    var buddy = library.Person("Buddy");
    var anna = library.Person("Anna");
    var items = new List<string>();
    var buddyFaces = new List<string>();
    for (var index = 0; index < 3; index++)
    {
      var item = library.AddItem($"b{index}", $"2020-0{index + 1}-10T10:00:00");
      items.Add(item);
      buddyFaces.Add(library.AddFace(item, faces.Face("buddy")));
    }

    var withAnna = library.AddItem("anna", "2020-05-01T10:00:00");
    items.Add(withAnna);
    var annaFace = library.AddFace(withAnna, faces.Face("anna"));
    library.Run("faces.assign", new { personId = buddy }, buddyFaces.ToArray());
    library.Run("faces.assign", new { personId = anna }, new[] { annaFace });
    library.Run("people.update", new { coverFaceId = buddyFaces[1] }, new[] { buddy }, surface: "person_page");
    library.Run("links.add", new { kind = "friend" }, new[] { buddy, anna }, surface: "person_page");
    library.Sweep(items.ToArray());
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_people WHERE person_id = $id;", ("$id", buddy)) == 3, "The person is in their three photos.");

    library.Fails("people.makePet", null, new[] { buddy, anna }, "targets");
    var made = library.Run("people.makePet", new { species = "cat" }, new[] { buddy }, surface: "person_page");
    Require(library.Scalar<string>("SELECT kind || '|' || species || '|' || COALESCE(portrait_face_id, 'none') || '|' || cover_minnex_item_id FROM persons WHERE id = $id;", ("$id", buddy)) == $"pet|cat|none|{items[1]}", "The person is a cat, and the photo of their portrait is their cover.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM pet_photos WHERE pet_id = $id;", ("$id", buddy)) == 3, "Every photo they were in stays with the pet.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM face_answers WHERE person_id = $id;", ("$id", buddy)) == 0 && library.Scalar<long>("SELECT COUNT(*) FROM face_answers WHERE answer = 'not_a_face';") == 3, "The faces named as them are marked as not a face.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM person_links;") == 0, "Their links to people go.");
    library.Sweep(items.ToArray());
    var listed = library.Queries.List(null, false, false, 0, 50)["people"]!.AsArray().Select(person => person!["id"]!.GetValue<string>()).ToArray();
    Require(listed.SequenceEqual(new[] { anna }), "The People list no longer holds them.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_people WHERE person_id = $id AND faced = 1;", ("$id", buddy)) == 0 && library.Scalar<long>("SELECT COUNT(*) FROM item_people WHERE person_id = $id;", ("$id", buddy)) == 3, "No face of a person puts them in a photo any more; the photos put with the pet have it in them.");
    var pets = new PetQueries(library.Path).List()["pets"]!.AsArray();
    Require(pets.Count == 1 && pets[0]!["photoCount"]!.GetValue<int>() == 3 && pets[0]!["speciesLabel"]!.GetValue<string>() == "Cat", "The pets list holds them with their three photos.");
    library.Fails("people.makePet", null, new[] { buddy }, "targets[0]");

    library.Run("undo", new { changeSetId = made.ChangeSetId }, surface: "person_page");
    library.Sweep(items.ToArray());
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_people WHERE person_id = $id;", ("$id", buddy)) == 3 && library.Scalar<long>("SELECT COUNT(*) FROM pet_photos;") == 0 && library.Scalar<long>("SELECT COUNT(*) FROM person_links;") == 1, "Undo gives back the person with their faces, photos and links.");

    library.Run("people.makePet", null, new[] { buddy }, surface: "person_page");
    var back = library.Run("pets.makePerson", null, new[] { buddy }, surface: "person_page");
    Require(library.Scalar<string>("SELECT COALESCE(kind, 'person') || '|' || COALESCE(species, 'none') FROM persons WHERE id = $id;", ("$id", buddy)) == "person|none" && back.Derivations.Contains("leaves:pet"), "A pet can be a person again.");
    library.Fails("pets.makePerson", null, new[] { buddy }, "targets[0]");
  }

  private static void PetPhotosAreAddedTakenOutAndFollowMerges()
  {
    using var library = new IntentTestLibrary();
    var rex = library.Run("pets.create", new { name = "Rex", species = "dog" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var first = library.AddItem();
    var second = library.AddItem();
    var added = library.Run("pets.addPhotos", new { petId = rex }, new[] { first, second }, surface: "library_selection_bar");
    Require(added.AffectedMinnexItemIds.OrderBy(id => id).SequenceEqual(new[] { first, second }.OrderBy(id => id)) && added.Derivations.Contains("leaves:pet"), "The result names the photos, and the pet filter follows them.");
    Require(library.Run("pets.addPhotos", new { petId = rex }, new[] { first }).LogIds.Count == 0, "A photo that is the pet's already changes nothing.");

    library.Run("pets.removePhotos", new { petId = rex }, new[] { second }, surface: "person_page");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM pet_photos WHERE pet_id = $id;", ("$id", rex)) == 1, "A photo is taken out of the pet.");
    var undoRemove = library.Run("undo", new { changeSetId = library.Scalar<string>("SELECT id FROM intent_change_sets WHERE command = 'pets.removePhotos';") });
    Require(undoRemove.Revert!.Reverted == 1 && library.Scalar<long>("SELECT COUNT(*) FROM pet_photos WHERE pet_id = $id;", ("$id", rex)) == 2, "Undo puts it back.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM sqlite_schema WHERE name = 'pet_photo_rejections';") == 0, "No photo is said not to be a pet: the pet's faces are answered as faces are.");

    var survivor = library.AddItem();
    using (var connection = PipelineSqlite.OpenReadWrite(library.Path))
    using (PipelineSqlite.TakeWriteTurn(library.Path))
    using (var transaction = connection.BeginTransaction(deferred: false))
    {
      library.Service.CarryMerge(connection, transaction, survivor, first);
      transaction.Commit();
    }

    Require(library.Scalar<long>("SELECT COUNT(*) FROM pet_photos WHERE pet_id = $id AND minnex_item_id = $item;", ("$id", rex), ("$item", survivor)) == 1, "A photo merged into another makes that photo the pet's.");

    var split = library.AddItem();
    using (var connection = PipelineSqlite.OpenReadWrite(library.Path))
    using (PipelineSqlite.TakeWriteTurn(library.Path))
    using (var transaction = connection.BeginTransaction(deferred: false))
    {
      library.Service.CarrySplit(connection, transaction, survivor, split, "file_copy_moved");
      transaction.Commit();
    }

    Require(library.Scalar<long>("SELECT COUNT(*) FROM pet_photos WHERE pet_id = $id AND minnex_item_id = $item;", ("$id", rex), ("$item", split)) == 1, "A photo split off a pet's photo is the pet's too.");
  }

  private static void SpeciesFollowTheTagsOfEachReading()
  {
    using var library = new FaceTestLibrary();
    var vocabularies = Vocabularies("Cat", "Dog", "Fjord", "Puppy");
    var withDog = library.AddItem("dog", "2021-01-01T10:00:00");
    var withBoth = library.AddItem("both", "2021-01-02T10:00:00");
    var withNone = library.AddItem("none", "2021-01-03T10:00:00");
    Read(library, vocabularies, withDog, 1, 3, 2);
    Read(library, vocabularies, withBoth, 0, 1);
    Read(library, vocabularies, withNone, 2);
    Require(library.Rows("SELECT minnex_item_id, species FROM item_species ORDER BY species, minnex_item_id;").SequenceEqual(new[] { $"{withBoth}|cat", $"{withBoth}|dog", $"{withDog}|dog" }.OrderBy(row => row.Split('|')[1], StringComparer.Ordinal).ThenBy(row => row, StringComparer.Ordinal)), "Each photo holds the species its tags name, once each.");

    var before = library.Rows("SELECT minnex_item_id, species FROM item_species ORDER BY 1, 2;");
    Read(library, vocabularies, withDog, 1, 3, 2);
    Require(library.Rows("SELECT minnex_item_id, species FROM item_species ORDER BY 1, 2;").SequenceEqual(before), "Reading a photo again gives the same rows.");
    Read(library, vocabularies, withBoth, 2);
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_species WHERE minnex_item_id = $id;", ("$id", withBoth)) == 0 && library.Scalar<long>("SELECT COUNT(*) FROM item_species WHERE minnex_item_id = $id;", ("$id", withDog)) == 1, "A photo read again with other tags holds the species of those, and no other photo changes.");
  }

  private static void ThePetFilterHoldsPhotosUnderTheirSpecies()
  {
    using var library = new FaceTestLibrary();
    var rex = library.Run("pets.create", new { name = "Rex", species = "dog" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var tom = library.Run("pets.create", new { name = "Tom", species = "cat" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var empty = library.Run("pets.create", new { name = "Ghost" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var a = library.AddItem("a");
    var b = library.AddItem("b");
    var c = library.AddItem("c");
    library.Run("pets.addPhotos", new { petId = rex }, new[] { a, b }, surface: "person_page");
    library.Run("pets.addPhotos", new { petId = tom }, new[] { b }, surface: "person_page");
    library.Run("setPersonHidden", new { hidden = true }, new[] { tom });

    var source = new PetFacetSource();
    var batch = new FacetIndexBatch();
    foreach (var definition in source.Dimensions)
    {
      batch.DefineDimension(definition);
    }

    var ordinals = new Dictionary<string, int>(StringComparer.Ordinal);
    foreach (var id in new[] { a, b, c })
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
    Require(index.LeavesOf(ordinals[a], "pet").SequenceEqual(new[] { PetFacetSource.NodeId(rex) }), "A photo holds its pet.");
    Require(index.LeavesOf(ordinals[b], "pet").Order(StringComparer.Ordinal).SequenceEqual(new[] { PetFacetSource.NodeId(rex), PetFacetSource.NodeId(tom) }.Order(StringComparer.Ordinal)), "A photo of two pets holds both.");
    Require(index.LeavesOf(ordinals[c], "pet").Count == 0, "A photo without a pet holds none.");
    Require(index.FindNode("pet", PetFacetSource.NodeId(rex))!.ParentId == PetFacetSource.SpeciesNodeId("dog") && index.FindNode("pet", PetFacetSource.SpeciesNodeId("cat"))!.Label == "Cat", "Pets are filed under their species.");
    Require(index.FindNode("pet", PetFacetSource.NodeId(tom))!.Flags.HasFlag(FacetNodeFlags.Hidden), "A hidden pet's value is flagged hidden.");
    Require(index.FindNode("pet", PetFacetSource.NodeId(empty)) is null, "A pet without photos has no value.");
  }

  /// <summary>
  /// A fill takes away the values an earlier fill made that no pet has now: the species no pet with photos is of, and a
  /// pet made a person, even when the fill reads only some of the photos. A species that still holds a pet stays.
  /// </summary>
  private static void ThePetFilterLosesTheValuesNoPetHas()
  {
    using var library = new FaceTestLibrary();
    var rex = library.Run("pets.create", new { name = "Rex", species = "dog" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var pip = library.Run("pets.create", new { name = "Pip", species = "dog" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var tom = library.Run("pets.create", new { name = "Tom", species = "cat" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var a = library.AddItem("a");
    var b = library.AddItem("b");
    var c = library.AddItem("c");
    library.Run("pets.addPhotos", new { petId = rex }, new[] { a }, surface: "person_page");
    library.Run("pets.addPhotos", new { petId = pip }, new[] { b }, surface: "person_page");
    library.Run("pets.addPhotos", new { petId = tom }, new[] { c }, surface: "person_page");
    var index = new FacetIndex();
    Fill(library, index, a, b, c);
    Require(index.FindNode("pet", PetFacetSource.SpeciesNodeId("cat")) is not null, "Every species of a pet with photos has a value.");

    library.Run("people.update", new { name = "Tom2", species = "horse" }, new[] { tom }, surface: "person_page");
    Fill(library, index, c);
    Require(index.FindNode("pet", PetFacetSource.SpeciesNodeId("cat")) is null, "A species no pet is of any more goes.");
    Require(index.FindNode("pet", PetFacetSource.NodeId(tom)) is { } moved && moved.Label == "Tom2" && moved.ParentId == PetFacetSource.SpeciesNodeId("horse"), "The pet is filed under its new species with its new name.");

    library.Run("pets.makePerson", null, new[] { pip }, surface: "person_page");
    Fill(library, index, a);
    Require(index.FindNode("pet", PetFacetSource.NodeId(pip)) is null && index.LeavesOf(OrdinalOf(library, b), "pet").Count == 0, "A pet made a person goes, though the fill read none of its photos.");
    Require(index.FindNode("pet", PetFacetSource.SpeciesNodeId("dog")) is not null && index.FindNode("pet", PetFacetSource.NodeId(rex)) is not null, "A species that still holds a pet stays.");
  }

  private static int OrdinalOf(FaceTestLibrary library, string minnexItemId) => library.Scalar<int>("SELECT ordinal FROM minnex_items WHERE id = $id;", ("$id", minnexItemId));

  /// <summary>Fills the Pets dimension of the index for these photos, as a refresh of them does.</summary>
  private static void Fill(FaceTestLibrary library, FacetIndex index, params string[] minnexItemIds)
  {
    var source = new PetFacetSource();
    var batch = new FacetIndexBatch();
    foreach (var definition in source.Dimensions)
    {
      batch.DefineDimension(definition);
    }

    var items = minnexItemIds.Select(id => new FacetItem(id, OrdinalOf(library, id))).ToList();
    foreach (var item in items)
    {
      batch.AddItem(item.Ordinal);
    }

    using (var connection = library.Open())
    {
      source.Fill(batch, connection, items, CancellationToken.None);
    }

    index.Apply(batch);
  }

  private static void OnlyAPersonIsAPetsOwner()
  {
    using var library = new IntentTestLibrary();
    var rex = library.Run("pets.create", new { name = "Rex", species = "dog" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var tom = library.Run("pets.create", new { name = "Tom", species = "cat" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var anna = library.Run("people.create", new { name = "Anna" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var ben = library.Run("people.create", new { name = "Ben" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    library.Fails("links.add", new { kind = "sibling" }, new[] { anna, rex }, "payload.kind", "person_page");
    library.Fails("links.add", new { kind = "pet" }, new[] { anna, rex }, "payload.kind", "person_page");
    library.Fails("links.add", new { kind = "owner" }, new[] { rex, tom }, "targets[1]", "person_page");
    library.Fails("links.add", new { kind = "owner" }, new[] { anna, ben }, "payload.kind", "person_page");
    library.Run("links.add", new { kind = "owner" }, new[] { anna, rex }, surface: "person_page");
    library.Run("links.add", new { kind = "pet" }, new[] { tom, ben }, surface: "person_page");
    var queries = new PetQueries(library.Path);
    Require(queries.Get(rex)!["owners"]!.AsArray().Select(owner => owner!["personId"]!.GetValue<string>()).SequenceEqual(new[] { anna }), "The pet's owner is the person linked as its owner.");
    Require(queries.Get(tom)!["owners"]!.AsArray().Select(owner => owner!["personId"]!.GetValue<string>()).SequenceEqual(new[] { ben }), "The link read from the pet's side names the owner too.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM person_circles;") == 0, "An owner link puts nobody in a circle.");
    Require(queries.Get(anna) is null && queries.Get("person_unknown") is null, "Only a pet is read as a pet.");
  }

  /// <summary>
  /// The species of photos read before they were kept come from the readings' stored tags, a few readings a write turn:
  /// no reading is made again, nothing else changes, a stop goes on where it stopped, and another vocabulary fills again.
  /// </summary>
  private static void SpeciesOfPhotosReadBeforeAreFilledFromTheirStoredTags()
  {
    Require(ReadImageStageExecutor.StageVersion == 2, "The species are no rule of the reading: no photo is read again for them.");
    using var library = new FaceTestLibrary();
    var vocabularies = Vocabularies("Cat", "Dog", "Fjord", "Puppy");
    var items = Enumerable.Range(0, 5).Select(index => library.AddItem($"f{index}", $"2021-04-0{index + 1}T10:00:00")).ToList();
    Read(library, vocabularies, items[0], 1);
    Read(library, vocabularies, items[1], 0, 3);
    Read(library, vocabularies, items[2], 2);
    Read(library, vocabularies, items[3], 3);
    Read(library, vocabularies, items[4]);
    var expected = library.Rows("SELECT minnex_item_id, species FROM item_species ORDER BY 1, 2;");
    var readings = library.Rows("SELECT id, minnex_item_id, stage_version, read_at, hex(tags) FROM image_readings ORDER BY id;");
    Require(expected.Count == 4, "A reading writes the species its tags name.");
    library.Execute("DELETE FROM item_species;");

    var log = new List<string>();
    Require(ItemSpeciesFill.Run(library.Path, vocabularies, log.Add, CancellationToken.None, readingsPerTurn: 2) == 5, "Every reading is filled.");
    Require(library.Rows("SELECT minnex_item_id, species FROM item_species ORDER BY 1, 2;").SequenceEqual(expected), "The fill writes what the readings wrote.");
    Require(library.Rows("SELECT id, minnex_item_id, stage_version, read_at, hex(tags) FROM image_readings ORDER BY id;").SequenceEqual(readings) && library.Scalar<long>("SELECT COUNT(*) FROM engine_requests;") == 0, "No reading changes and nothing is asked for.");
    Require(log.Count == 2 && log[0].Contains("No photo is read again", StringComparison.Ordinal) && log[1].Contains("5 photos", StringComparison.Ordinal), $"The log says what runs; got {string.Join(" / ", log)}.");
    using (var connection = library.Open())
    {
      Require(ItemSpeciesFill.Read(connection) == new ItemSpeciesFill.Progress(true, 5), "The fill is done.");
    }

    Require(ItemSpeciesFill.Run(library.Path, vocabularies, _ => { }, CancellationToken.None) == 0, "A fill that is done fills nothing again.");

    // A start that stopped after the first two readings goes on from the third.
    library.Execute("DELETE FROM item_species; UPDATE item_species_fill SET done = 0, readings = 2, after_reading_id = (SELECT id FROM image_readings ORDER BY id LIMIT 1 OFFSET 1);");
    Require(ItemSpeciesFill.Run(library.Path, vocabularies, _ => { }, CancellationToken.None, readingsPerTurn: 2) == 3, "The fill goes on where it stopped.");
    Require(library.Rows("SELECT DISTINCT minnex_item_id FROM item_species ORDER BY 1;").SequenceEqual(new[] { items[3] }), "The readings filled before are not filled again.");
    using (var connection = library.Open())
    {
      Require(ItemSpeciesFill.Read(connection) == new ItemSpeciesFill.Progress(true, 5), "It counts every reading once.");
    }

    var other = Vocabularies("Cat", "Dog", "Fjord", "Puppy", "Horse");
    Require(ItemSpeciesFill.Run(library.Path, other, _ => { }, CancellationToken.None) == 5, "Another tag vocabulary fills every reading again.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_species;") == 0 && library.Scalar<string>("SELECT tag_vocabulary_id FROM item_species_fill;") == other.Tags!.Id, "Tags of another vocabulary name no species until they are read again.");
  }

  /// <summary>A hidden pet veils its photos wherever the library draws or counts one, as a hidden person does; a pet made a person again veils nothing.</summary>
  private static void AHiddenPetsPhotosAreKeptOutWhereverAPhotoIsDrawn()
  {
    using var library = new FaceTestLibrary();
    var rex = library.Run("pets.create", new { name = "Rex", species = "dog" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var items = Enumerable.Range(0, 3).Select(index => library.AddItem($"h{index}", $"2021-05-0{index + 1}T10:00:00")).ToArray();
    foreach (var item in items)
    {
      Assess(library, item);
    }

    var two = new[] { items[0], items[1] }.Order(StringComparer.Ordinal).ToArray();
    library.Run("pets.addPhotos", new { petId = rex }, two, surface: "person_page");
    string shown;
    using (var connection = library.Open())
    {
      Require(ShownItems.KeptOutOf(connection, items).Count == 0, "A pet's photos show.");
      shown = ShownTrips.Key(connection);
    }

    library.Run("setPersonHidden", new { hidden = true }, new[] { rex }, surface: "person_page");
    string hidden;
    using (var connection = library.Open())
    {
      Require(ShownItems.KeptOutOf(connection, items).Order(StringComparer.Ordinal).SequenceEqual(two), "A hidden pet's photos are kept out of sight.");
      Require(ShownItems.Of(connection, items).SequenceEqual(new[] { items[2] }), "Only the other photo may show.");
      using var command = connection.CreateCommand();
      command.CommandText = $"SELECT minnex_item_id FROM ({ShownItems.KeptOutSet}) ORDER BY 1;";
      var set = new List<string>();
      using (var reader = command.ExecuteReader())
      {
        while (reader.Read())
        {
          set.Add(reader.GetString(0));
        }
      }

      Require(set.SequenceEqual(two), "The set of photos kept out holds them.");
      Require(new CopiesTidyEvidence().Readings(connection, items).Where(entry => entry.Value.Veiled).Select(entry => entry.Key).Order(StringComparer.Ordinal).SequenceEqual(two), "Tidy reads them as veiled.");
      hidden = ShownTrips.Key(connection);
      Require(hidden != shown, "The trips are told again without them.");
    }

    library.Run("pets.addPhotos", new { petId = rex }, new[] { items[2] }, surface: "person_page");
    using (var connection = library.Open())
    {
      Require(ShownTrips.Key(connection) != hidden && ShownItems.KeptOutOf(connection, items).Count == 3, "A photo put with a hidden pet is kept out too, and the trips follow.");
    }

    Require(new PetQueries(library.Path).Get(rex)!["photoCount"]!.GetValue<int>() == 3, "Its own page counts them.");
    library.Run("pets.makePerson", null, new[] { rex }, surface: "person_page");
    using (var connection = library.Open())
    {
      Require(ShownItems.KeptOutOf(connection, items).Count == 0, "The photos kept for a pet that became a person veil nothing.");
    }

    library.Run("people.remove", null, new[] { rex }, surface: "person_page");
    Require(library.Scalar<string>("SELECT state FROM persons WHERE id = $id;", ("$id", rex)) == "removed", "A person who was a pet can be removed: the photos kept for the pet are not theirs.");
  }

  /// <summary>A pet's cover is a photo the library draws as it is; its count counts what the Library counts.</summary>
  private static void APetsCoverAndCountsFollowWhatTheLibraryDraws()
  {
    using var library = new FaceTestLibrary();
    var rex = library.Run("pets.create", new { name = "Rex", species = "dog" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var plain = library.AddItem("plain", "2021-06-01T10:00:00");
    var blurred = library.AddItem("blurred", "2021-06-02T10:00:00");
    var notChecked = library.AddItem("unchecked", "2021-06-03T10:00:00");
    Assess(library, plain);
    Assess(library, blurred, "blurred");
    Unassess(library, notChecked);
    library.Run("pets.addPhotos", new { petId = rex }, new[] { plain, blurred, notChecked }, surface: "person_page");
    var queries = new PetQueries(library.Path);
    Require(queries.Get(rex)!["cover"]!["minnexItemId"]!.GetValue<string>() == notChecked, "With sensitivity off by default, an unchecked photo is eligible immediately as the newest cover.");
    library.Run("settings.set", new { key = "sensitive.enabled", value = true }, surface: "settings");
    library.Run("settings.set", new { key = "sensitive.flagged", value = "blur" }, surface: "settings");
    Require(queries.Get(rex)!["cover"]!["minnexItemId"]!.GetValue<string>() == plain, "Under Blur, the newest clear assessed photo is the cover.");
    library.Run("people.update", new { coverMinnexItemId = blurred }, new[] { rex }, surface: "person_page");
    Require(queries.Get(rex)!["cover"]!["minnexItemId"]!.GetValue<string>() == plain && queries.List()["pets"]![0]!["cover"]!["minnexItemId"]!.GetValue<string>() == plain, "A blurred cover is never shown: the People card shows another.");
    Assess(library, blurred, "not_sensitive");
    Require(queries.Get(rex)!["cover"]!["minnexItemId"]!.GetValue<string>() == blurred, "The cover chosen shows once it can be seen.");
    Require(queries.Get(rex)!["photoCount"]!.GetValue<int>() == 3, "The count counts what the Library counts: blurred and unchecked photos are in it.");

    // Automatic cover selection prefers higher pick_score over blindly newest captured_at.
    var bella = library.Run("pets.create", new { name = "Bella", species = "cat" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var sharpOlder = library.AddItem("sharp_older", "2021-01-01T10:00:00");
    var blurryNewer = library.AddItem("blurry_newer", "2024-06-01T10:00:00");
    Assess(library, sharpOlder);
    Assess(library, blurryNewer);
    library.Execute("""
        INSERT INTO pick_scores (minnex_item_id, pick_score, sensitive_penalty, scored_at)
        VALUES
          ($sharp, 86.0, 0, '2026-06-01T00:00:00Z'),
          ($blur,  22.0, 0, '2026-06-01T00:00:00Z');
        """, ("$sharp", sharpOlder), ("$blur", blurryNewer));
    library.Run("pets.addPhotos", new { petId = bella }, new[] { sharpOlder, blurryNewer }, surface: "person_page");
    Require(queries.Get(bella)!["cover"]!["minnexItemId"]!.GetValue<string>() == sharpOlder,
        "PetQueries automatic cover picks the higher-pick_score clear photo instead of blindly choosing the newest photo.");
  }

  private static void CountsStopAtAThousand()
  {
    using var library = new FaceTestLibrary();
    var rex = library.Run("pets.create", new { name = "Rex", species = "dog" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    library.Execute("""
        WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < 1001)
        INSERT INTO minnex_items (id, canonical_file_copy_id, display_name, captured_at, created_at, updated_at)
        SELECT printf('minnex_item_many_%04d', i), printf('file_copy_many_%04d', i), 'many', printf('2020-01-01T10:%02d:%02d', i / 60 % 60, i % 60), '2026-10-31T10:00:00.000Z', '2026-10-31T10:00:00.000Z' FROM n;
        """);
    library.Execute("INSERT INTO item_species (minnex_item_id, species) SELECT id, 'dog' FROM minnex_items WHERE id LIKE 'minnex_item_many_%' AND id > 'minnex_item_many_0500';");
    library.Execute("""
        INSERT INTO item_sensitivity (minnex_item_id, assessed, policy_id, faces, detector, out_of_sight, assessed_at, state)
        SELECT id, 1, 'p', 'no_faces', 'read', 0, '2026-01-01T00:00:00Z', 'not_sensitive' FROM minnex_items WHERE id LIKE 'minnex_item_many_%';
        """);
    library.Execute("INSERT INTO pet_photos (pet_id, minnex_item_id, added_at, change_id) SELECT $pet, id, '2026-10-31', 'c' FROM minnex_items WHERE id LIKE 'minnex_item_many_%';", ("$pet", rex));
    var queries = new PetQueries(library.Path);
    var pet = queries.Get(rex)!;
    Require(pet["photoCount"]!.GetValue<int>() == PetQueries.MaxCounted && pet["photoCountMore"]!.GetValue<bool>(), "A count stops at a thousand and says there are more.");
    library.Execute("DELETE FROM pet_photos WHERE minnex_item_id > 'minnex_item_many_0400';");
    Require(queries.Get(rex)!["photoCount"]!.GetValue<int>() == 401 && !queries.Get(rex)!["photoCountMore"]!.GetValue<bool>(), "Counts under a thousand are exact.");
  }

  /// <summary>A file that names a person is never taken for a pet of the same name; a name only a pet has makes no person.</summary>
  private static void APetsNameNeverTakesAPersonsName()
  {
    using var library = new IntentTestLibrary();
    var max = library.Run("pets.create", new { name = "Max", species = "dog" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    library.Run("people.update", new { alsoCalled = new[] { "Bob" } }, new[] { max }, surface: "person_page");
    var rex = library.Run("pets.create", new { name = "Rex", species = "dog" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var maxPerson = library.Run("people.create", new { name = "Max" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var bob = library.Run("people.create", new { name = "Bobby" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    library.Run("people.update", new { alsoCalled = new[] { "Bob" } }, new[] { bob }, surface: "person_page");
    using var connection = library.Open();
    var byName = EmbeddedPersonNames.PersonsByName(connection, PeopleInputs.ReadPersons(connection));
    Require(byName[EmbeddedPersonNames.Key("Max")] == maxPerson && byName[EmbeddedPersonNames.Key("Bob")] == bob, "A person's name and other name win over a pet's made earlier.");
    Require(byName[EmbeddedPersonNames.Key("Rex")] == rex, "A name only a pet has stands for the pet.");
    var names = new[] { new EmbeddedItemNames(new List<EmbeddedPersonName>(), new List<string> { "Rex", "Max", "Nora" }) };
    Require(EmbeddedPersonNames.Unknown(names, byName).SequenceEqual(new[] { "Nora" }), "A file naming the pet makes no person of its name.");
  }

  /// <summary>
  /// Through PeopleService: a file with a Pet region Nora and a second file naming Nora without a box create one pet
  /// Nora with both photos and no person Nora; a file with only unnamed regions creates no person, pet, or item_people
  /// row, and undoing its import takes back no person.
  /// </summary>
  private static void APetRegionAndBoxlessNameMakeOnePetAndUnnamedRegionsMakeNone()
  {
    using var library = new FaceTestLibrary();
    var withRegion = LibraryTestRecords.AddFile(library.Path, "job_nora", library.SourceRoot, "nora/IMG_1.jpg", "n1");
    var withTag = LibraryTestRecords.AddFile(library.Path, "job_nora", library.SourceRoot, "nora/IMG_2.jpg", "n2");
    var unnamedOnly = LibraryTestRecords.AddFile(library.Path, "job_unnamed", library.SourceRoot, "unnamed/IMG_3.jpg", "u3");
    using (var connection = library.Open())
    using (var command = connection.CreateCommand())
    {
      EmbeddedPersonNames.Replace(command, withRegion.RevisionId, [new EmbeddedPersonName("Nora", EmbeddedPersonNames.FilePetSource, new FaceBox(0.5, 0.5, 0.2, 0.2))]);
      EmbeddedPersonNames.Replace(command, withTag.RevisionId, [new EmbeddedPersonName("Nora", EmbeddedPersonNames.PersonInImageTag, null)]);
      EmbeddedPersonNames.Replace(command, unnamedOnly.RevisionId, [
        new EmbeddedPersonName(null, EmbeddedPersonNames.FileSource, new FaceBox(0.3, 0.3, 0.15, 0.15)),
        new EmbeddedPersonName(null, EmbeddedPersonNames.FilePetSource, new FaceBox(0.7, 0.6, 0.2, 0.2)),
      ]);
    }

    library.People.EnsureLoaded();
    library.Sweep(withRegion.MinnexItemId, withTag.MinnexItemId, unnamedOnly.MinnexItemId);

    Require(library.Scalar<long>("SELECT COUNT(*) FROM persons WHERE lower(name) = 'nora' AND kind IS NULL;") == 0, "No person Nora is created.");
    var pets = library.Rows("SELECT id FROM persons WHERE name = 'Nora' AND kind = 'pet' AND state = 'active';");
    Require(pets.Count == 1, $"One active pet Nora is created: {string.Join(",", pets)}");
    var noraId = pets[0];
    var memberItems = library.Rows("SELECT minnex_item_id FROM pet_photo_members WHERE pet_id = $pet ORDER BY minnex_item_id;", ("$pet", noraId));
    var expectedItems = new[] { withRegion.MinnexItemId, withTag.MinnexItemId }.Order(StringComparer.Ordinal).ToArray();
    Require(memberItems.SequenceEqual(expectedItems), $"Both photos are with pet Nora: {string.Join(",", memberItems)}");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM persons WHERE state = 'active';") == 1, "Unnamed-only file creates no person or pet.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_people WHERE minnex_item_id = $item;", ("$item", unnamedOnly.MinnexItemId)) == 0, "Unnamed-only file creates no item_people row.");

    ImportUndo.Undo(library.Path, "job_unnamed", () => DateTimeOffset.Parse("2026-10-03T16:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture), new EngineDerivationRequests(library.Path));
    Require(library.Scalar<long>("SELECT COUNT(*) FROM persons WHERE id = $pet AND state = 'active';", ("$pet", noraId)) == 1, "Undoing the unnamed-only import takes back no person or pet.");
  }

  private static void APetIsNeverTheUserNorAtAHome()
  {
    using var library = new IntentTestLibrary();
    var rex = library.Run("pets.create", new { name = "Rex", species = "dog" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var anna = library.Run("people.create", new { name = "Anna" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    library.Fails("settings.set", new { key = IntentSettings.Me, value = rex }, null, "payload.value", "settings");
    library.Run("settings.set", new { key = IntentSettings.Me, value = anna }, surface: "settings");
    library.Fails("homes.add", new { kind = "home", location = new { lat = 59.9, lon = 10.7 } }, new[] { rex }, "targets[0]", "person_page");
    library.Fails("homes.add", new { kind = "home", location = new { lat = 59.9, lon = 10.7 }, stays = new[] { new { personId = rex } } }, new[] { anna }, "payload.stays[0].personId", "person_page");
  }

  /// <summary>A photo's being a pet's and a pet's cover follow merges and splits.</summary>
  private static void WhatWasSaidOfAPetsPhotoGoesWithItsMergesAndSplits()
  {
    using var library = new IntentTestLibrary();
    var rex = library.Run("pets.create", new { name = "Rex", species = "dog" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var cover = library.AddItem();
    var survivor = library.AddItem();
    library.Run("pets.addPhotos", new { petId = rex }, new[] { cover }, surface: "person_page");
    library.Run("people.update", new { coverMinnexItemId = cover }, new[] { rex }, surface: "person_page");
    Carry(library, (connection, transaction) => library.Service.CarryMerge(connection, transaction, survivor, cover));
    Require(library.Scalar<string>("SELECT cover_minnex_item_id FROM persons WHERE id = $id;", ("$id", rex)) == survivor, "A cover merged into another photo is that photo.");

    var split = library.AddItem();
    Carry(library, (connection, transaction) => library.Service.CarrySplit(connection, transaction, survivor, split, "file_copy_moved"));
    Require(library.Scalar<long>("SELECT COUNT(*) FROM pet_photos WHERE pet_id = $id AND minnex_item_id = $item;", ("$id", rex), ("$item", split)) == 1, "A copy split off a pet's photo is the pet's photo too.");
  }

  /// <summary>
  /// A library made before pets (persons without their columns, links whose kinds have no owner or pet) gains them when
  /// the schema is applied at its start, keeping every row; one that has them is left as it is.
  /// </summary>
  private static void ALibraryFromBeforePetsGainsThem()
  {
    using var library = new IntentTestLibrary();
    var anna = library.Run("people.create", new { name = "Anna" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var ben = library.Run("people.create", new { name = "Ben" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    library.Run("links.add", new { kind = "sibling" }, new[] { anna, ben }, surface: "person_page");
    var persons = IntentSchema.Part.Statements.Single(statement => statement.Contains("CREATE TABLE IF NOT EXISTS persons (", StringComparison.Ordinal));
    var links = IntentSchema.Part.Statements.Single(statement => statement.Contains("CREATE TABLE IF NOT EXISTS person_links (", StringComparison.Ordinal));
    var oldPersons = string.Join('\n', persons.Split('\n').Where(line => !line.Contains("kind", StringComparison.Ordinal) && !line.Contains("species", StringComparison.Ordinal) && !line.Contains("cover_minnex_item_id", StringComparison.Ordinal)));
    var oldLinks = links.Replace(", 'owner', 'pet'", string.Empty, StringComparison.Ordinal);
    Require(oldPersons != persons && oldLinks != links, "The schema text of before pets is made from this one.");
    using (var connection = library.Open())
    using (var command = connection.CreateCommand())
    {
      // A library made before pets has no view of the pets' photos either; the schema makes it again.
      command.CommandText = $"""
          DROP VIEW IF EXISTS pet_photo_members;
          ALTER TABLE persons RENAME TO persons_now;
          {oldPersons}
          INSERT INTO persons (id, name, sex, born, died, favourite, hidden, state, merged_into_person_id, portrait_face_id, created_by, created_at, updated_at)
          SELECT id, name, sex, born, died, favourite, hidden, state, merged_into_person_id, portrait_face_id, created_by, created_at, updated_at FROM persons_now;
          DROP TABLE persons_now;
          ALTER TABLE person_links RENAME TO person_links_now;
          {oldLinks}
          INSERT INTO person_links SELECT * FROM person_links_now;
          DROP TABLE person_links_now;
          CREATE INDEX IF NOT EXISTS idx_person_links_high ON person_links(person_high_id);
          """;
      command.ExecuteNonQuery();
    }

    Require(library.Scalar<long>("SELECT COUNT(*) FROM pragma_table_info('persons') WHERE name = 'kind';") == 0, "The library is as one made before pets.");
    for (var start = 0; start < 2; start++)
    {
      using var connection = library.Open();
      using var transaction = connection.BeginTransaction();
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      TestLibrarySchema.Apply(command);
      transaction.Commit();
    }

    Require(library.Scalar<long>("SELECT COUNT(*) FROM pragma_table_info('persons') WHERE name IN ('kind', 'species', 'cover_minnex_item_id');") == 3, "Persons gains the pet columns.");
    Require(library.Rows("SELECT name FROM persons ORDER BY name;").SequenceEqual(new[] { "Anna", "Ben" }) && library.Scalar<string>("SELECT kind FROM person_links;") == "sibling", "Every row is kept.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM sqlite_schema WHERE name = 'idx_person_links_high';") == 1 && library.Scalar<long>("SELECT COUNT(*) FROM sqlite_schema WHERE name LIKE '%before_pets';") == 0, "The links keep their index and nothing of the old table is left.");
    var rex = library.Run("pets.create", new { name = "Rex", species = "dog" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    library.Run("links.add", new { kind = "owner" }, new[] { anna, rex }, surface: "person_page");
    Require(new PetQueries(library.Path).Get(rex)!["owners"]!.AsArray().Count == 1, "A pet and its owner can be kept.");
  }

  private static void Carry(IntentTestLibrary library, Action<SqliteConnection, SqliteTransaction> carry)
  {
    using var connection = PipelineSqlite.OpenReadWrite(library.Path);
    using var turn = PipelineSqlite.TakeWriteTurn(library.Path);
    using var transaction = connection.BeginTransaction(deferred: false);
    carry(connection, transaction);
    transaction.Commit();
  }

  private static ImageReadingVocabularies Vocabularies(params string[] labels) =>
      new(ImageVocabulary.LoadDefault(), SensitivePolicy.LoadDefault(), () => TagVocabulary.FromLabels(labels));

  /// <summary>The sensitive check of a photo, as the assessment writes it.</summary>
  private static void Assess(FaceTestLibrary library, string minnexItemId, string state = "not_sensitive", int outOfSight = 0) =>
      library.Execute("""
          INSERT INTO item_sensitivity (minnex_item_id, assessed, policy_id, faces, detector, out_of_sight, assessed_at, state)
          VALUES ($id, 1, 'p', 'no_faces', 'read', $out, '2026-01-01T00:00:00Z', $state)
          ON CONFLICT (minnex_item_id) DO UPDATE SET assessed = 1, not_assessed_reason = NULL, out_of_sight = excluded.out_of_sight, state = excluded.state;
          """, ("$id", minnexItemId), ("$out", outOfSight), ("$state", state));

  /// <summary>A photo whose sensitive check has not run yet.</summary>
  private static void Unassess(FaceTestLibrary library, string minnexItemId) =>
      library.Execute("""
          INSERT INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector, out_of_sight, assessed_at, state)
          VALUES ($id, 0, 'waiting_for_detector', 'p', 'pending', 'pending', 0, '2026-01-01T00:00:00Z', NULL)
          ON CONFLICT (minnex_item_id) DO UPDATE SET assessed = 0, not_assessed_reason = excluded.not_assessed_reason, out_of_sight = 0, state = NULL;
          """, ("$id", minnexItemId));

  /// <summary>Reads a photo with the tags at these positions of the vocabulary.</summary>
  private static void Read(FaceTestLibrary library, ImageReadingVocabularies vocabularies, string minnexItemId, params int[] tags)
  {
    var reading = new ImageReading(
        ModelCatalog.SiglipBaseId,
        vocabularies.Vocabulary.Id,
        vocabularies.Policy.Id,
        null,
        vocabularies.Tags?.Id,
        null,
        new ContentTypeReading("photo", 0.9),
        tags,
        0.01,
        100,
        null,
        new Dictionary<string, double>());
    using var connection = library.Open();
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    ImageReadingStore.UpsertReading(command, minnexItemId, minnexItemId, reading, vocabularies, ReadImageStageExecutor.StageVersion, "2026-10-31T10:00:00.000Z");
    transaction.Commit();
  }

  private static void Require(bool condition, string message) => IntentTestSupport.Require(condition, message);
}
