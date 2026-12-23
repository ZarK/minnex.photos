using System.Globalization;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.People;

/// <summary>
/// What persons, pets, and regions an export writes per file: steps 1 to 4 for named persons and pets, boxless names
/// (with pets gated by <see cref="ExportPeople.PetsWithRegion(Microsoft.Data.Sqlite.SqliteConnection, string, Minnex.Photos.Pipeline.MediaFormatCatalog?)"/>),
/// hidden vs merged/removed/unnamed persons, <c>allRegions</c> (steps 5 to 7 including <c>not_a_face</c> exclusion and
/// overlap deduplication), pair partners, derivative exports, video files, drawn faces, and orientation 6 inversion.
/// </summary>
internal static class ExportPeopleTests
{
  public static void Run()
  {
    NamedPersonsPetsAndBoxlessNames();
    HiddenMergedRemovedAndUnnamedPersons();
    AllRegionsIncludesUnownedAndNonOverlappingStoredRegionsAfterNamed();
    PairPartnerDerivativeAndVideoCarryNamesOnly();
    OrientationSixTurnsUprightBoxToStored();
    Console.WriteLine("Export people tests passed.");
  }

  private static void NamedPersonsPetsAndBoxlessNames()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(131);
    var animals = new SyntheticFaces(132, FaceLearningSet.AnimalDimensions);

    var anna = library.Person("Anna");
    var ben = library.Person("Ben");
    var carl = library.Person("Carl");
    var drawnPerson = library.Person("Dora");
    var nora = library.Run("pets.create", new { name = "Nora", species = "dog" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var milo = library.Run("pets.create", new { name = "Milo", species = "cat" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var rex = library.Run("pets.create", new { name = "Rex", species = "dog" }, surface: "people_page").Created["personId"]!.GetValue<string>();

    // Photo 1: Step 1 (Anna's detected face + Dora's drawn face), Step 2 (Ben's unmatched region),
    // Step 3 (Nora's animal face), Step 4 (Milo's unmatched pet region), boxless Carl, boxless Rex.
    var photo1 = library.AddItem("p1", "2024-06-01T10:00:00");
    var copy1 = CopyOf(library, photo1);
    var rev1 = RevisionOf(library, photo1);
    var annaFace = library.AddFace(photo1, faces.Face("anna"), x: 0.2, y: 0.3, w: 0.1, h: 0.12);
    var noraFace = library.AddAnimalFace(photo1, "dog", animals.Face("nora"), x: 0.7, y: 0.6, w: 0.2, h: 0.22);
    library.Run("faces.assign", new { personId = anna }, [annaFace]);
    library.Run("faces.assign", new { personId = nora }, [noraFace]);
    var drawnFace = library.Run("faces.draw", new { box = new[] { 0.85, 0.25, 0.1, 0.12 }, personId = drawnPerson }, [photo1]).Created["faceId"]!.GetValue<string>();
    library.Execute("UPDATE faces SET revision_id = $rev, file_copy_id = $copy WHERE id = $face;", ("$rev", rev1), ("$copy", copy1), ("$face", drawnFace));

    using (var connection = library.Open())
    using (var command = connection.CreateCommand())
    {
      EmbeddedPersonNames.Replace(command, rev1, [
        new EmbeddedPersonName("Ben", EmbeddedPersonNames.FileSource, new FaceBox(0.4, 0.3, 0.15, 0.15)),
        new EmbeddedPersonName("Milo", EmbeddedPersonNames.FilePetSource, new FaceBox(0.6, 0.8, 0.18, 0.16)),
        new EmbeddedPersonName("Carl", EmbeddedPersonNames.PersonInImageTag, null),
      ]);
    }

    library.Run("pets.addPhotos", new { petId = rex }, [photo1], surface: "person_page");
    library.Sweep(photo1);

    // Photo 2: boxless Nora and boxless Rex (no animal faces, no pet regions on this photo).
    var photo2 = library.AddItem("p2", "2024-06-02T10:00:00");
    var copy2 = CopyOf(library, photo2);
    library.Run("pets.addPhotos", new { petId = nora }, [photo2], surface: "person_page");
    library.Run("pets.addPhotos", new { petId = rex }, [photo2], surface: "person_page");
    library.Sweep(photo2);

    // Photo 3: video file carrying Nora (should NOT qualify Nora for PetsWithRegion on its own).
    var photo3 = library.AddItem("p3", "2024-06-03T10:00:00");
    var copy3 = CopyOf(library, photo3);
    var noraVideoFace = library.AddAnimalFace(photo3, "dog", animals.Face("nora"), x: 0.5, y: 0.5, w: 0.2, h: 0.2);
    library.Run("faces.assign", new { personId = nora }, [noraVideoFace]);
    library.Sweep(photo3);

    // Store two exports: one with image files (photo1 + photo2), one with video only (photo3 as clip.mp4).
    library.Execute("""
        INSERT INTO exports (id, target_folder, settings, created_at) VALUES
            ('exp_img', 'C:/exp', '{}', '2026-01-01T00:00:00Z'),
            ('exp_vid', 'C:/exp2', '{}', '2026-01-01T00:00:00Z');
        INSERT INTO export_files (export_id, item_index, seq, minnex_item_id, role, file_copy_id, relative_folder, file_name, bytes) VALUES
            ('exp_img', 0, 0, $p1, 'visual', $c1, '', 'p1.jpg', 100),
            ('exp_img', 1, 0, $p2, 'visual', $c2, '', 'p2.jpg', 100),
            ('exp_vid', 0, 0, $p3, 'visual', $c3, '', 'p3.mp4', 100);
        """, ("$p1", photo1), ("$c1", copy1), ("$p2", photo2), ("$c2", copy2), ("$p3", photo3), ("$c3", copy3));

    using var read = library.Open();
    var petsWithRegion = ExportPeople.PetsWithRegion(read, "exp_img");
    Require(petsWithRegion.SetEquals([nora, milo]) && !petsWithRegion.Contains(rex),
        $"PetsWithRegion holds Nora (Step 3) and Milo (Step 4) and excludes Rex (no region): {string.Join(",", petsWithRegion)}");
    var videoOnlyPets = ExportPeople.PetsWithRegion(read, "exp_vid");
    Require(videoOnlyPets.Count == 0, $"A video-only export gives no PetsWithRegion: {string.Join(",", videoOnlyPets)}");

    var p1People = ExportPeople.Read(read, photo1, copy1, video: false, allRegions: false, petsWithRegion);
    var summary = string.Join(";", p1People.Regions.Select(r => string.Create(CultureInfo.InvariantCulture, $"{r.Name ?? "<null>"}:{r.Type}:{r.X:0.00},{r.Y:0.00},{r.W:0.00},{r.H:0.00}")));
    Require(summary == "Anna:Face:0.20,0.30,0.10,0.12;Dora:Face:0.85,0.25,0.10,0.12;Ben:Face:0.40,0.30,0.15,0.15;Nora:Pet:0.70,0.60,0.20,0.22;Milo:Pet:0.60,0.80,0.18,0.16",
        $"Steps 1-4 produce named Face and Pet regions in order: {summary}");
    Require(p1People.Names.SequenceEqual(["Carl"]), $"Only Carl is named without a box (Rex is omitted because PetsWithRegion lacks Rex): {string.Join(",", p1People.Names)}");

    // Photo 2 has boxless Nora (in petsWithRegion) and boxless Rex (not in petsWithRegion).
    var p2People = ExportPeople.Read(read, photo2, copy2, video: false, allRegions: false, petsWithRegion);
    Require(p2People.Regions.Count == 0 && p2People.Names.SequenceEqual(["Nora"]),
        $"Boxless Nora is written when in PetsWithRegion; Rex is not: {string.Join(",", p2People.Names)}");

    // When persons and pets are both boxless, persons come first (sorted), then pets (sorted).
    library.Execute("INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ($p2, $carl, 0), ($p2, $anna, 0);",
        ("$p2", photo2), ("$carl", carl), ("$anna", anna));
    library.Run("pets.addPhotos", new { petId = milo }, [photo2], surface: "person_page");
    var orderedNames = ExportPeople.Read(read, photo2, copy2, video: false, allRegions: false, petsWithRegion).Names;
    Require(orderedNames.SequenceEqual(["Anna", "Carl", "Milo", "Nora"]),
        $"Boxless names order persons alphabetically first, then pets alphabetically: {string.Join(",", orderedNames)}");
  }

  private static void HiddenMergedRemovedAndUnnamedPersons()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(133);
    var hidden = library.Person("Hidden Person");
    var merged = library.Person("Merged Person");
    var target = library.Person("Target Person");
    var removed = library.Person("Removed Person");
    var blank = library.Person("BlankTemp");
    library.Execute("UPDATE persons SET name = '   ' WHERE id = $id;", ("$id", blank));
    library.Execute("UPDATE persons SET hidden = 1 WHERE id = $id;", ("$id", hidden));
    library.Execute("UPDATE persons SET merged_into_person_id = $target WHERE id = $id;", ("$target", target), ("$id", merged));
    library.Execute("UPDATE persons SET state = 'removed' WHERE id = $id;", ("$id", removed));

    var item = library.AddItem("hmru", "2024-06-04T10:00:00");
    var copy = CopyOf(library, item);
    var fHidden = library.AddFace(item, faces.Face("h"), x: 0.2, y: 0.3, w: 0.1, h: 0.1);
    var fMerged = library.AddFace(item, faces.Face("m"), x: 0.4, y: 0.3, w: 0.1, h: 0.1);
    var fRemoved = library.AddFace(item, faces.Face("r"), x: 0.6, y: 0.3, w: 0.1, h: 0.1);
    var fBlank = library.AddFace(item, faces.Face("b"), x: 0.8, y: 0.3, w: 0.1, h: 0.1);
    library.Execute("""
        INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES
            ($item, $h, 1), ($item, $m, 1), ($item, $r, 1), ($item, $b, 1);
        INSERT INTO face_people (face_id, owner_person_id, owner_by, updated_at) VALUES
            ($fh, $h, 'user', '2026-01-01'), ($fm, $m, 'user', '2026-01-01'),
            ($fr, $r, 'user', '2026-01-01'), ($fb, $b, 'user', '2026-01-01');
        """,
        ("$item", item), ("$h", hidden), ("$m", merged), ("$r", removed), ("$b", blank),
        ("$fh", fHidden), ("$fm", fMerged), ("$fr", fRemoved), ("$fb", fBlank));

    using var connection = library.Open();
    var defaultRead = ExportPeople.Read(connection, item, copy, video: false, allRegions: false, new HashSet<string>());
    Require(defaultRead.Regions.Count == 1 && defaultRead.Regions[0].Name == "Hidden Person" && defaultRead.Names.Count == 0,
        $"Hidden active named person is written; merged, removed, and blank-named persons give nothing by default: {string.Join(",", defaultRead.Regions.Select(r => r.Name ?? "<null>"))}");

    // With allRegions true, merged/removed/blank-named faces become unnamed regions after Hidden Person.
    var allRead = ExportPeople.Read(connection, item, copy, video: false, allRegions: true, new HashSet<string>());
    Require(allRead.Regions.Count == 4 && allRead.Regions[0].Name == "Hidden Person" && allRead.Regions.Skip(1).All(r => r.Name is null && r.Type == ExportPeople.FaceType),
        $"With allRegions true, non-named/inactive owners' faces become unnamed regions after named regions: {allRead.Regions.Count}");
  }

  private static void AllRegionsIncludesUnownedAndNonOverlappingStoredRegionsAfterNamed()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(134);
    var animals = new SyntheticFaces(135, FaceLearningSet.AnimalDimensions);
    var anna = library.Person("Anna");
    var unnamedPerson = library.Person("UnnamedTemp");
    library.Execute("UPDATE persons SET name = NULL WHERE id = $id;", ("$id", unnamedPerson));

    var item = library.AddItem("allr", "2024-06-05T10:00:00");
    var copy = CopyOf(library, item);
    var rev = RevisionOf(library, item);

    var namedFace = library.AddFace(item, faces.Face("anna"), x: 0.15, y: 0.20, w: 0.10, h: 0.10);
    var unownedFace = library.AddFace(item, faces.Face("stranger"), x: 0.40, y: 0.20, w: 0.10, h: 0.10);
    var unnamedOwnerFace = library.AddFace(item, faces.Face("anon"), x: 0.65, y: 0.20, w: 0.10, h: 0.10);
    var notAFace = library.AddFace(item, faces.Face("falsepos"), x: 0.85, y: 0.20, w: 0.10, h: 0.10);
    var unownedAnimal = library.AddAnimalFace(item, "cat", animals.Face("cat"), x: 0.20, y: 0.70, w: 0.15, h: 0.15);

    library.Run("faces.assign", new { personId = anna }, [namedFace]);
    library.Run("faces.assign", new { personId = unnamedPerson }, [unnamedOwnerFace]);
    library.Run("faces.markNotFace", new { }, [notAFace]);

    // Stored unnamed rows:
    // - overlaps unownedFace at IoU = 0.5 -> skipped! (same y, h, w=0.10, shifted x by 0.10/3 => intersection = 2/3, union = 4/3 => IoU = 0.5)
    // - overlaps unownedFace at IoU ~= 0.1 -> kept! (shifted x so intersection ~ 0.1818 * w => IoU = 0.1)
    // - separate unnamed Pet region -> kept as Pet!
    using (var connection = library.Open())
    using (var command = connection.CreateCommand())
    {
      EmbeddedPersonNames.Replace(command, rev, [
        new EmbeddedPersonName(null, EmbeddedPersonNames.FileSource, new FaceBox(0.40 + (0.10 / 3.0), 0.20, 0.10, 0.10)),
        new EmbeddedPersonName(null, EmbeddedPersonNames.FileSource, new FaceBox(0.40 + (0.10 * 9.0 / 11.0), 0.20, 0.10, 0.10)),
        new EmbeddedPersonName(null, EmbeddedPersonNames.FilePetSource, new FaceBox(0.80, 0.75, 0.12, 0.12)),
      ]);
    }

    library.Sweep(item);

    using var read = library.Open();
    var off = ExportPeople.Read(read, item, copy, video: false, allRegions: false, new HashSet<string>());
    Require(off.Regions.Count == 1 && off.Regions[0].Name == "Anna",
        $"With allRegions false, only named region Anna is returned: {off.Regions.Count}");

    var on = ExportPeople.Read(read, item, copy, video: false, allRegions: true, new HashSet<string>());
    Require(on.Regions.Count == 6,
        $"With allRegions true: 1 named (Anna) + 2 unnamed faces (unowned + unnamed owner, not_a_face excluded) + 1 unnamed animal + 2 non-overlapping stored rows (IoU 0.5 skipped, IoU 0.1 and Pet kept), got {on.Regions.Count}");
    Require(on.Regions[0].Name == "Anna" && on.Regions[0].Type == ExportPeople.FaceType, "Named region comes first.");
    Require(on.Regions.Skip(1).All(r => r.Name is null), "All subsequent regions have Name null.");
    Require(on.Regions[1].Type == ExportPeople.FaceType && on.Regions[2].Type == ExportPeople.FaceType, "Steps 5 faces come after named.");
    Require(on.Regions[3].Type == ExportPeople.PetType, "Step 6 animal face comes next.");
    Require(on.Regions[4].Type == ExportPeople.FaceType && on.Regions[5].Type == ExportPeople.PetType,
        $"Step 7 non-overlapping stored rows keep their Face/Pet types: {on.Regions[4].Type}, {on.Regions[5].Type}");
  }

  private static void PairPartnerDerivativeAndVideoCarryNamesOnly()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(136);
    var anna = library.Person("Anna");
    var item = library.AddItem("pair", "2024-06-06T10:00:00");
    var face = library.AddFace(item, faces.Face("anna"), x: 0.5, y: 0.5, w: 0.2, h: 0.2);
    library.Run("faces.assign", new { personId = anna }, [face]);
    library.Sweep(item);

    var partnerRev = library.AddCopy(item, "pair_raw");
    var partnerCopy = library.Scalar<string>("SELECT file_copy_id FROM file_copy_revisions WHERE id = $rev;", ("$rev", partnerRev));
    var primaryCopy = CopyOf(library, item);

    using var connection = library.Open();
    var partner = ExportPeople.Read(connection, item, partnerCopy, video: false, allRegions: true, new HashSet<string>());
    Require(partner.Regions.Count == 0 && partner.Names.SequenceEqual(["Anna"]),
        $"The other file of a pair (different revision) gets names only: regions={partner.Regions.Count} names={string.Join(",", partner.Names)}");

    var derivative = ExportPeople.Read(connection, item, fileCopyId: null, video: false, allRegions: true, new HashSet<string>());
    Require(derivative.Regions.Count == 0 && derivative.Names.SequenceEqual(["Anna"]),
        $"A derivative export (null fileCopyId) gets names only: regions={derivative.Regions.Count} names={string.Join(",", derivative.Names)}");

    var video = ExportPeople.Read(connection, item, primaryCopy, video: true, allRegions: true, new HashSet<string>());
    Require(video.Regions.Count == 0 && video.Names.SequenceEqual(["Anna"]),
        $"A video file gets names only: regions={video.Regions.Count} names={string.Join(",", video.Names)}");
  }

  private static void OrientationSixTurnsUprightBoxToStored()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(137);
    var anna = library.Person("Anna");
    var item = library.AddItem("rot6", "2024-06-07T10:00:00");
    var copy = CopyOf(library, item);
    var rev = RevisionOf(library, item);
    library.Execute("""
        INSERT INTO file_copy_resolutions (revision_id, orientation, display_name, resolution_version, resolved_at)
        VALUES ($rev, 6, 'rot6', 'metadata-resolution-v4', '2026-01-01T00:00:00Z');
        """, ("$rev", rev));
    var face = library.AddFace(item, faces.Face("anna"), x: 0.8, y: 0.3, w: 0.1, h: 0.2);
    library.Run("faces.assign", new { personId = anna }, [face]);
    library.Sweep(item);

    using var connection = library.Open();
    var region = ExportPeople.Read(connection, item, copy, video: false, allRegions: false, new HashSet<string>()).Regions.Single();
    Require(Math.Abs(region.X - 0.3) < 1e-9 && Math.Abs(region.Y - 0.2) < 1e-9 && Math.Abs(region.W - 0.2) < 1e-9 && Math.Abs(region.H - 0.1) < 1e-9,
        $"Orientation 6 upright (0.8, 0.3, 0.1, 0.2) exports as stored (0.3, 0.2, 0.2, 0.1), got ({region.X}, {region.Y}, {region.W}, {region.H})");
  }

  private static string CopyOf(FaceTestLibrary library, string minnexItemId) =>
      library.Scalar<string>("SELECT canonical_file_copy_id FROM minnex_items WHERE id = $id;", ("$id", minnexItemId));

  private static string RevisionOf(FaceTestLibrary library, string minnexItemId) =>
      library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", minnexItemId));

  private static void Require(bool condition, string message) => FaceStageTests.Require(condition, message);
}
