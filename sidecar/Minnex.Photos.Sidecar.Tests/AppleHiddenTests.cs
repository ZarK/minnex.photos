using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// Photos hidden in Apple Photos, and the bursts Apple Photos recorded, read from osxphotos records. The hidden photo is a real
/// record of the osxphotos project (real-26.1/Pumpkins4); the burst frames are generated from a real record, because the
/// project's libraries hold no burst (see Fixtures/osxphotos/NOTICE.md). The goals that read a running engine are in
/// <see cref="HiddenSummaryTests"/>.
/// </summary>
internal static class AppleHiddenTests
{
  public static async Task RunAsync()
  {
    await TheSettingDecidesWhetherAHiddenPhotoIsKeptOutOfSightAsync();
    await AllCopiesOfAPhotoHideWithItAsync();
    await AnUnpickedBurstFrameIsNotAHiddenPhotoAsync();
    await TheSightStampMovesWithTheHiddenPhotosAndTheSettingAsync();
    FramesOfAnAppleBurstFormOneStackWithTheCoverTheyPicked();
    AppleAndCameraBurstsAreOneStackWhenAFrameHasBoth();
  }

  private static string Fixtures() => Path.Combine(FingerprintRepositoryTestSupport.FindRepoRoot(AppContext.BaseDirectory), "sidecar", "Minnex.Photos.Sidecar.Tests", "Fixtures", "osxphotos");

  /// <summary>The record of a fixture file as the library keeps it.</summary>
  internal static ApplePhotosRecords.Row Record(string set, string name)
  {
    using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(Fixtures(), set, $"{name}.osxphotos.json")));
    return ApplePhotosRecords.Of(document.RootElement)!;
  }

  /// <summary>Stores a record as the metadata extraction does, for the active revision of a file copy.</summary>
  internal static void Store(SqliteConnection connection, string revisionId, ApplePhotosRecords.Row row)
  {
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    ApplePhotosRecords.Replace(command, revisionId, row);
    transaction.Commit();
  }

  /// <summary>A second file copy of a photo, in another folder of the source folder, with its own revision. Returns its revision id.</summary>
  internal static string AddCopy(SqliteConnection connection, string minnexItemId, string relativePath)
  {
    var key = Guid.NewGuid().ToString("N")[..8];
    using var command = connection.CreateCommand();
    command.CommandText = """
        INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, size, modified_time, active_revision_id, first_seen_at, state_changed_at)
        SELECT $copy, source_folder_id, $path, lower(substr($path, 1, instr($path, '/') - 1)), lower(substr($path, instr($path, '/') + 1)), file_format, minnex_item_id, 'present', size, modified_time, $revision, first_seen_at, state_changed_at
        FROM file_copies WHERE minnex_item_id = $item AND state <> 'replaced' LIMIT 1;
        INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at)
        SELECT $revision, $copy, 1, 'active', size, modified_time, first_seen_at FROM file_copies WHERE id = $copy;
        INSERT INTO file_copy_paths (file_copy_id, seq, source_folder_id, relative_path, first_seen_at)
        SELECT id, 1, source_folder_id, relative_path, first_seen_at FROM file_copies WHERE id = $copy;
        """;
    command.Parameters.AddWithValue("$copy", $"file_copy_extra_{key}");
    command.Parameters.AddWithValue("$revision", $"file_copy_revision_extra_{key}");
    command.Parameters.AddWithValue("$path", relativePath);
    command.Parameters.AddWithValue("$item", minnexItemId);
    command.ExecuteNonQuery();
    return $"file_copy_revision_extra_{key}";
  }

  /// <summary>Marks a photo hidden in Apple Photos with the real record of Pumpkins4, on a copy of its own in another folder.</summary>
  internal static void Hide(LibraryViewTestLibrary library, string minnexItemId)
  {
    using var connection = library.Open();
    Store(connection, AddCopy(connection, minnexItemId, "Backup/hidden-" + minnexItemId + ".jpg"), Record("real-26.1", "Pumpkins4.jpg"));
  }

  private static string ActiveRevision(LibraryViewTestLibrary library, string minnexItemId) =>
      (string)library.Scalar("SELECT active_revision_id FROM file_copies WHERE minnex_item_id = $id AND state <> 'replaced' ORDER BY id LIMIT 1;", ("$id", minnexItemId))!;

  private static void SetApplePreference(LibraryViewTestLibrary library, string? value) =>
      library.Execute(value is null
          ? "DELETE FROM library_settings WHERE key = 'apple.hidden';"
          : "INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES ('apple.hidden', '\"" + value + "\"', 'c', '2026-01-01T00:00:00.000Z');");

  private static HashSet<string> KeptOut(LibraryViewTestLibrary library, params string[] ids)
  {
    using var connection = library.Open();
    return ShownItems.KeptOutOf(connection, ids);
  }

  private static HashSet<string> OutOfSightSet(LibraryViewTestLibrary library)
  {
    using var connection = library.Open();
    using var command = connection.CreateCommand();
    command.CommandText = ShownItems.KeptOutSet + ";";
    using var reader = command.ExecuteReader();
    var ids = new HashSet<string>(StringComparer.Ordinal);
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids;
  }

  private static async Task TheSettingDecidesWhetherAHiddenPhotoIsKeptOutOfSightAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var plain = library.AddItem("plain", "Photos/plain.jpg", "2024-07-01T10:00:00");
    var pumpkins = library.AddItem("pumpkins", "Export/Pumpkins4.jpg", "2018-09-28T15:39:59");
    using (var connection = library.Open())
    {
      Store(connection, ActiveRevision(library, pumpkins.Id), Record("real-26.1", "Pumpkins4.jpg"));
      Require(Record("real-26.1", "Pumpkins4.jpg").Hidden, "The real record of Pumpkins4 says the photo is hidden in Apple Photos.");
    }

    Require(KeptOut(library, plain.Id, pumpkins.Id).SetEquals(new[] { pumpkins.Id }), "Without the setting stored, a photo hidden in Apple Photos is kept out of sight, and a photo with no record is not.");
    SetApplePreference(library, "hide");
    Require(KeptOut(library, plain.Id, pumpkins.Id).SetEquals(new[] { pumpkins.Id }), "The setting hide keeps it out.");
    Require(OutOfSightSet(library).SetEquals(new[] { pumpkins.Id }), "The set every page reads keeps out the same photo.");
    SetApplePreference(library, "show");
    Require(KeptOut(library, plain.Id, pumpkins.Id).Count == 0 && OutOfSightSet(library).Count == 0, "The setting show brings it back, at once.");
    SetApplePreference(library, "hide");
    Require(KeptOut(library, pumpkins.Id).Count == 1, "And hide keeps it out again.");

    // It is a switch of its own: a checked, not sensitive photo is still kept out by it, and shows when the library shows such photos.
    library.MarkAllChecked();
    Require(KeptOut(library, pumpkins.Id).Count == 1, "A checked, not sensitive photo hidden in Apple Photos is kept out.");
    SetApplePreference(library, "show");
    Require(KeptOut(library, pumpkins.Id).Count == 0, "It shows when the library shows such photos.");
  }

  private static async Task AllCopiesOfAPhotoHideWithItAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var photo = library.AddItem("photo", "Export/Pumpkins4.jpg", "2018-09-28T15:39:59");
    var twin = library.AddItem("twin", "Export/twin.jpg", "2018-09-28T15:40:00");
    using (var connection = library.Open())
    {
      // The hidden record is on the copy in the export; the same photo also lies in another folder, with no record of its own.
      Store(connection, ActiveRevision(library, photo.Id), Record("real-26.1", "Pumpkins4.jpg"));
      AddCopy(connection, photo.Id, "Backup/Pumpkins4.jpg");
      // Another photo has the hidden record only on its second copy.
      Store(connection, AddCopy(connection, twin.Id, "Backup/twin.jpg"), Record("real-26.1", "Pumpkins4.jpg"));
    }

    Require(KeptOut(library, photo.Id, twin.Id).SetEquals(new[] { photo.Id, twin.Id }), "A photo with one copy hidden in Apple Photos is hidden whole, whichever of its copies says so.");
    Require(OutOfSightSet(library).SetEquals(new[] { photo.Id, twin.Id }), "Pages that read many photos keep out both.");
    library.Execute("UPDATE file_copies SET state = 'replaced' WHERE relative_path IN ('Export/Pumpkins4.jpg', 'Backup/twin.jpg');");
    Require(KeptOut(library, photo.Id, twin.Id).Count == 0, "A copy that was replaced no longer hides the photo: only the records of active copies count.");
  }

  private static async Task AnUnpickedBurstFrameIsNotAHiddenPhotoAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var frames = Enumerable.Range(1, 3).Select(index => library.AddItem($"frame{index}", $"Export/IMG_B{index}.JPG", $"2019-07-04T16:24:0{index}")).ToArray();
    using (var connection = library.Open())
    {
      for (var index = 0; index < 3; index++)
      {
        Store(connection, ActiveRevision(library, frames[index].Id), Record("generated", $"burst-frame-{index + 1}"));
      }
    }

    Require(KeptOut(library, frames.Select(frame => frame.Id).ToArray()).Count == 0, "A frame of a burst nobody picked is no hidden photo: it only sits in its stack (generated records).");
    Require(OutOfSightSet(library).Count == 0, "No page keeps a burst frame out of sight.");
  }

  private static async Task TheSightStampMovesWithTheHiddenPhotosAndTheSettingAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var photo = library.AddItem("photo", "Export/Pumpkins4.jpg", "2018-09-28T15:39:59");
    long Stamp()
    {
      using var connection = library.Open();
      return AiSchema.ReadSightStamp(connection);
    }

    var start = Stamp();
    using (var connection = library.Open())
    {
      Store(connection, ActiveRevision(library, photo.Id), Record("real-26.1", "Pumpkins4.jpg"));
    }

    var arrived = Stamp();
    Require(arrived > start, "A record that says hidden moves the stamp, so cached reads notice.");
    SetApplePreference(library, "show");
    var changed = Stamp();
    Require(changed > arrived, "The setting moves it.");
    SetApplePreference(library, "hide");
    Require(Stamp() > changed, "And so does changing it back.");
    var before = Stamp();
    using (var connection = library.Open())
    {
      Store(connection, ActiveRevision(library, photo.Id), Record("real-26.1", "wedding.jpg"));
    }

    Require(Stamp() > before, "A record that said hidden and no longer does moves it.");
    before = Stamp();
    using (var connection = library.Open())
    {
      Store(connection, ActiveRevision(library, photo.Id), Record("real-26.1", "IMG_1994.JPG"));
    }

    Require(Stamp() == before, "A record of a photo that is not hidden changes nothing about what is seen.");
  }

  private static string[] Members(CopyStageTestLibrary library, long stackId) =>
      library.Rows("SELECT minnex_item_id FROM stack_members WHERE stack_id = $id ORDER BY position;", ("$id", stackId)).ToArray();

  private static string RevisionOfItem(CopyStageTestLibrary library, string minnexItemId) =>
      library.Scalar<string>("SELECT active_revision_id FROM file_copies WHERE minnex_item_id = $id;", ("$id", minnexItemId))!;

  private static void FramesOfAnAppleBurstFormOneStackWithTheCoverTheyPicked()
  {
    using var library = new CopyStageTestLibrary();
    // Three frames hours apart that the files do not say are a burst: only Apple Photos' records say it (generated records: the
    // real libraries of the osxphotos project hold no burst). No look-alike joins them either.
    var items = Enumerable.Range(1, 3)
        .Select(index => library.AddFile($"f{index}", $"export/IMG_B{index}.JPG", CopyStageTestLibrary.Capture(time: $"2019-07-04T{15 + index}:00:00")))
        .ToArray();
    library.Run(library.FuseStage(), items);
    using (var connection = library.Open())
    {
      for (var index = 1; index <= 3; index++)
      {
        Store(connection, RevisionOfItem(library, $"minnex_item_f{index}"), Record("generated", $"burst-frame-{index}"));
      }
    }

    library.Run(library.StacksStage(), items);
    var stackId = library.OrdinalOf("minnex_item_f1");
    Require(Members(library, stackId).SequenceEqual(new[] { "minnex_item_f1", "minnex_item_f2", "minnex_item_f3" }), "Frames Apple Photos says belong to one burst are one stack in capture order, though the files carry no burst id and our own detection would not group them.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM stacks;") == 1, "One stack.");
    Require(
        library.Scalar<string>("SELECT cover_minnex_item_id || '|' || cover_by FROM stacks WHERE id = $id;", ("$id", stackId)) == "minnex_item_f2|apple",
        "The frame the person picked is the cover (the second frame, which Apple Photos also picked).");

    // The person picked the third frame, and Apple Photos' own pick stays the second: the person wins.
    library.Execute("UPDATE apple_photos_records SET burst_picked = 1 WHERE apple_uuid = 'B1111111-0000-4000-8000-000000000003'; UPDATE apple_photos_records SET burst_picked = 0 WHERE apple_uuid = 'B1111111-0000-4000-8000-000000000002';");
    library.Run(library.StacksStage(), items);
    Require(library.Scalar<string>("SELECT cover_minnex_item_id || '|' || cover_by FROM stacks;") == "minnex_item_f3|apple", "The frame the person picked wins over Apple Photos' own pick.");

    // Nobody picked: Apple Photos' pick.
    library.Execute("UPDATE apple_photos_records SET burst_picked = 0;");
    library.Run(library.StacksStage(), items);
    Require(library.Scalar<string>("SELECT cover_minnex_item_id || '|' || cover_by FROM stacks;") == "minnex_item_f2|apple", "Else the frame Apple Photos picked.");

    // No pick at all: our usual choice, the earliest frame while nothing is read of the pictures.
    library.Execute("UPDATE apple_photos_records SET burst_default_pick = 0;");
    library.Run(library.StacksStage(), items);
    Require(library.Scalar<string>("SELECT cover_minnex_item_id || '|' || cover_by FROM stacks;") == "minnex_item_f1|look", "Else the cover is chosen as always.");

    // A frame whose record no longer names the burst leaves its stack.
    library.Execute("DELETE FROM apple_photos_records WHERE apple_uuid = 'B1111111-0000-4000-8000-000000000003';");
    library.Run(library.StacksStage(), library.ItemFor("minnex_item_f3"));
    Require(Members(library, stackId).SequenceEqual(new[] { "minnex_item_f1", "minnex_item_f2" }), "A frame whose record no longer names the burst leaves its stack.");
  }

  private static void AppleAndCameraBurstsAreOneStackWhenAFrameHasBoth()
  {
    using var library = new CopyStageTestLibrary();
    // x1 and x2 carry a camera burst id in their files; x2 and x3 are one burst for Apple Photos. Neither replaces the other.
    var camera = new[] { "x1", "x2" }
        .Select((key, index) => library.AddFile(key, $"DCIM/{key}.JPG", CopyStageTestLibrary.Capture(time: $"2021-07-01T10:00:0{index}", burstId: "camera-burst")))
        .ToArray();
    var third = library.AddFile("x3", "DCIM/x3.JPG", CopyStageTestLibrary.Capture(time: "2021-07-01T10:00:02"));
    var apart = library.AddFile("x4", "DCIM/x4.JPG", CopyStageTestLibrary.Capture(time: "2021-07-01T10:00:03"));
    var items = camera.Append(third).Append(apart).ToArray();
    library.Run(library.FuseStage(), items);
    using (var connection = library.Open())
    {
      Store(connection, RevisionOfItem(library, "minnex_item_x2"), Record("generated", "burst-frame-2"));
      Store(connection, RevisionOfItem(library, "minnex_item_x3"), Record("generated", "burst-frame-3"));
      Store(connection, RevisionOfItem(library, "minnex_item_x4"), Record("generated", "caption-favorite"));
    }

    library.Run(library.StacksStage(), items);
    var stackId = library.OrdinalOf("minnex_item_x1");
    Require(Members(library, stackId).SequenceEqual(new[] { "minnex_item_x1", "minnex_item_x2", "minnex_item_x3" }), "A frame with both a camera burst id and an Apple Photos burst joins both: one stack of the three.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM stack_members WHERE minnex_item_id = 'minnex_item_x4';") == 0, "A photo whose record names no burst stays out.");
    Require(library.Scalar<string>("SELECT cover_minnex_item_id FROM stacks;") == "minnex_item_x2", "The frame Apple Photos picked is the cover.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
