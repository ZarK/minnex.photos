using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>Folders left out: what leaves, what stays, what comes back, and what a folder is said to hold.</summary>
internal static class FolderRulesTests
{
  private const string Nas = "source_nas";
  private const string Card = "source_card";

  public static void Run()
  {
    APhotoLeavesOnlyWhenEveryCopyIsLeftOut();
    AFolderCoversEverythingBelowItAndLaterFiles();
    KeepingTheFolderBringsItsPhotosBack();
    AKeptCopyOfALeftOutPhotoBringsItBack();
    ThePhotosThatCameBackStayOrAreLeftOutOnTheirOwn();
    NamesAnOldSyncBrokeAreReadAsTheyWereMeant();
    AFolderSaysWhatItHolds();
    AFolderThatHoldsOnlyFoldersIsLeftOutItself();
    EveryPhotoOfTheFolderIsTold();
    ALeftOutFolderMovesWithItsSourceFolder();
    APhotoWithNoCopyLeftStaysOut();
    LeavingOutAgainTakesAPhotoOffTheList();
    AMergeKeepsTheChoice();
  }

  private static void AFolderThatHoldsOnlyFoldersIsLeftOutItself()
  {
    using var library = new Library();
    library.Copy("january", Nas, "2019/01/january.jpg");
    using (var connection = library.Open())
    {
      var keys = FolderQueries.RealFolders(connection, Nas, ignoresCase: false, "2019");
      Require(keys.SequenceEqual(new[] { "2019" }), $"The rule is on the folder, not on those in it: {string.Join(", ", keys)}.");
      FolderRules.LeaveOut(connection, Nas, keys);
    }

    library.Copy("march", Nas, "2019/03/march.jpg");
    Require(library.Out().SequenceEqual(new[] { "january", "march" }), "A new folder in it is left out too.");
    var queries = new FolderQueries(library.Path);
    Require(queries.Holding(Nas, "2019")!["leftOut"]!.GetValue<bool>(), "The folder says it is left out.");
    Require(queries.Holding(Nas, "2019/03")!["leftOutWith"]!.GetValue<string>() == "NAS/2019", "A folder in it says what it is left out with.");
  }

  private static void EveryPhotoOfTheFolderIsTold()
  {
    using var library = new Library();
    library.Copy("both", Nas, "Junk/both.jpg");
    library.Copy("both", Card, "DCIM/both.jpg");
    using var connection = library.Open();
    var change = FolderRules.LeaveOut(connection, Nas, new[] { "Junk" });
    Require(change.Changed.Count == 0 && change.Touched.SequenceEqual(new[] { "both" }), "A photo that stays is told too, so Tidy lists it.");
  }

  private static void ALeftOutFolderMovesWithItsSourceFolder()
  {
    using var library = new Library();
    library.Copy("photo", Nas, "Junk/photo.jpg");
    library.LeaveOut(Nas, "Junk");
    library.Execute("""
        UPDATE OR REPLACE left_out_folders SET source_folder_id = 'source_card', folder_key = 'nas/' || folder_key WHERE source_folder_id = 'source_nas';
        UPDATE file_copies SET source_folder_id = 'source_card', folder_key = 'nas/' || folder_key;
        """);
    Require(library.Out().SequenceEqual(new[] { "photo" }) && library.Returned().Count == 0, "The photo stays out and is not told as come back.");
  }

  private static void APhotoWithNoCopyLeftStaysOut()
  {
    using var library = new Library();
    library.Copy("photo", Nas, "Junk/photo.jpg");
    library.LeaveOut(Nas, "Junk");
    library.Execute("UPDATE file_copies SET state = 'replaced';");
    Require(library.Out().SequenceEqual(new[] { "photo" }) && library.Returned().Count == 0, "A replaced file does not bring the photo back.");
  }

  private static void LeavingOutAgainTakesAPhotoOffTheList()
  {
    using var library = new Library();
    library.Copy("photo", Nas, "Junk/photo.jpg");
    library.LeaveOut(Nas, "Junk");
    library.Copy("photo", Card, "DCIM/photo.jpg");
    Require(library.Returned().SequenceEqual(new[] { "photo" }), "It came back.");
    library.Execute("UPDATE file_copies SET state = 'replaced' WHERE source_folder_id = 'source_card';");
    Require(library.Out().SequenceEqual(new[] { "photo" }) && library.Returned().Count == 0, "Without its kept copy it is out again and off the list.");
  }

  private static void AMergeKeepsTheChoice()
  {
    using var library = new Library();
    library.Copy("out", Nas, "Junk/one.jpg");
    library.Copy("own", Card, "DCIM/own.jpg");
    library.Copy("kept", Card, "DCIM/kept.jpg");
    library.LeaveOut(Nas, "Junk");
    library.Execute("INSERT INTO left_out_photos VALUES ('own', 'photo', '2026-10-31');");
    using var connection = library.Open();
    using var command = connection.CreateCommand();
    var carrier = new FolderRulesCarrier();
    carrier.Merge(command, "kept", "out", "2026-10-31");
    Require(library.Returned().SequenceEqual(new[] { "kept" }), "A left-out photo merged into a kept one has come back.");
    library.Copy("later", Card, "DCIM/later.jpg");
    carrier.Merge(command, "later", "own", "2026-10-31");
    Require(library.Out().SequenceEqual(new[] { "later" }), "A photo left out on its own stays out through a merge.");
  }

  private static void APhotoLeavesOnlyWhenEveryCopyIsLeftOut()
  {
    using var library = new Library();
    library.Copy("only", Nas, "Junk/only.jpg");
    library.Copy("both", Nas, "Junk/both.jpg");
    library.Copy("both", Card, "DCIM/both.jpg");

    var left = library.LeaveOut(Nas, "Junk");

    Require(left.SequenceEqual(new[] { "only" }), $"Only the photo with no copy elsewhere leaves; left: {string.Join(", ", left)}.");
    Require(library.Out().SequenceEqual(new[] { "only" }), "The photo with a kept copy stays.");
    using var connection = library.Open();
    Require(FolderRules.MixedAmong(connection, """["only","both"]""").SetEquals(new[] { "both" }), "The photo that stays through one copy is listed.");
  }

  private static void AFolderCoversEverythingBelowItAndLaterFiles()
  {
    using var library = new Library();
    library.Copy("deep", Nas, "Junk/a/b/deep.jpg");
    library.Copy("next", Nas, "Junk2/next.jpg");
    library.LeaveOut(Nas, "Junk");
    Require(library.Out().SequenceEqual(new[] { "deep" }), "Everything below the folder leaves, and a folder that only starts with its name does not.");

    library.Copy("later", Nas, "Junk/later.jpg");
    Require(library.Out().SequenceEqual(new[] { "deep", "later" }), "A file that shows up there later is left out too.");
  }

  private static void KeepingTheFolderBringsItsPhotosBack()
  {
    using var library = new Library();
    library.Copy("first", Nas, "Junk/first.jpg");
    library.Copy("second", Nas, "Other/second.jpg");
    library.LeaveOut(Nas, "Junk");
    library.LeaveOut(Nas, "Other");

    using var connection = library.Open();
    var back = FolderRules.Keep(connection, Nas, new[] { "Junk" });

    Require(back.Changed.SequenceEqual(new[] { "first" }), "The photos of the folder come back.");
    Require(library.Out().SequenceEqual(new[] { "second" }), "The other folder stays out.");
    Require(library.Returned().Count == 0, "A folder brought back is not a photo that came back by itself.");
  }

  private static void AKeptCopyOfALeftOutPhotoBringsItBack()
  {
    using var library = new Library();
    library.Copy("photo", Nas, "Junk/photo.jpg");
    library.LeaveOut(Nas, "Junk");
    library.Copy("arrival", Card, "DCIM/photo.jpg");

    // The new file joins the photo it is a copy of.
    library.Execute("UPDATE file_copies SET minnex_item_id = 'photo' WHERE minnex_item_id = 'arrival';");

    Require(library.Out().Count == 0, "A copy in a kept folder brings the photo back.");
    Require(library.Returned().SequenceEqual(new[] { "photo" }), "The photo that came back is listed.");
  }

  private static void ThePhotosThatCameBackStayOrAreLeftOutOnTheirOwn()
  {
    using var library = new Library();
    library.Copy("photo", Nas, "Junk/photo.jpg");
    library.LeaveOut(Nas, "Junk");
    library.Copy("photo", Card, "DCIM/one.jpg");
    using (var connection = library.Open())
    {
      Require(FolderRules.AnswerReturned(connection, leaveOut: true).SequenceEqual(new[] { "photo" }), "The answer takes the photos that came back.");
    }

    Require(library.Out().SequenceEqual(new[] { "photo" }) && library.Returned().Count == 0, "Left out on its own, it is out and not listed.");
    library.Copy("photo", Card, "DCIM/two.jpg");
    Require(library.Out().SequenceEqual(new[] { "photo" }), "A photo left out on its own stays out when a new copy arrives.");
  }

  private static void NamesAnOldSyncBrokeAreReadAsTheyWereMeant()
  {
    Require(FolderNames.Mend("BjÃ¸rn") == "Bjørn", "UTF-8 read in Windows-1252 is mended.");
    Require(FolderNames.Mend("Bj├╕rn") == "Bjørn", "UTF-8 read in code page 850 or 437 is mended.");
    Require(FolderNames.Mend("Bjørn") == "Bjørn", "A name that is right stays.");
    Require(FolderNames.Mend("Paris") == "Paris", "A plain name stays.");
    Require(FolderNames.LostLetters("Bj?rn", "Bjørn"), "A lost letter is the same name.");
    Require(!FolderNames.LostLetters("Hår", "Hær"), "Two names with real letters are two names.");
    Require(!FolderNames.LostLetters("Bj?rn", "Bjarn"), "A lost letter was not a plain one.");
  }

  private static void AFolderSaysWhatItHolds()
  {
    using var library = new Library();
    library.Copy("a", Nas, "Trip/a.jpg");
    library.Copy("b", Nas, "Trip/day/b.jpg");
    library.Copy("a", Card, "Backup/Trip/a.jpg");
    library.Copy("b", Card, "Backup/Trip/day/b.jpg");
    library.Copy("c", Nas, "BjÃ¸rn/c.jpg");
    library.Copy("d", Nas, "Bjørn/d.jpg");
    library.Copy("d", Card, "Elsewhere/d.jpg");
    library.Copy("e", Nas, "Bj?rn/e.jpg");

    var queries = new FolderQueries(library.Path);
    var trip = queries.Holding(Nas, "Trip")!;
    Require(trip["photos"]!.GetValue<int>() == 2 && trip["onlyHere"]!.GetValue<int>() == 0, "The photos of a folder and its subfolders are counted, and none lies only there.");
    Require(trip["sameAs"]!.AsArray().Select(path => (string?)path).SequenceEqual(new[] { "Card/Backup/Trip" }), $"A copy of the tree shows as the same at its root: {trip["sameAs"]!.ToJsonString()}.");

    var mended = queries.Holding(Nas, "Bjørn")!;
    Require(mended["photos"]!.GetValue<int>() == 2, "A broken name and the real one are one folder.");
    Require(mended["onlyHere"]!.GetValue<int>() == 1 && mended["alsoElsewhere"]!.GetValue<int>() == 1, "Photos that lie only there are told from those that lie elsewhere too.");
    Require(mended["elsewhere"]!.AsArray().Any(place => place!["path"]!.GetValue<string>() == "Card/Elsewhere"), "It says where the others lie.");
    Require(mended["looksLike"]!.AsArray().Select(path => (string?)path).SequenceEqual(new[] { "NAS/Bj?rn" }), $"A name with lost letters shows as maybe the same: {mended["looksLike"]!.ToJsonString()}.");

    using (var connection = library.Open())
    {
      FolderRules.LeaveOut(connection, Nas, FolderQueries.RealFolders(connection, Nas, ignoresCase: false, "Bjørn"));
    }

    Require(library.Out().SequenceEqual(new[] { "c" }), "Leaving out the one folder leaves out both spellings, and only what lies nowhere else.");
    Require(queries.Holding(Nas, "Bjørn")!["leftOut"]!.GetValue<bool>(), "The folder says it is left out.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private sealed class Library : IDisposable
  {
    private readonly string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "minnex.photos", "folder-rules", Guid.NewGuid().ToString("N"));

    public Library()
    {
      Directory.CreateDirectory(root);
      Path = System.IO.Path.Combine(root, "library.sqlite");
      using var connection = Open();
      using var command = connection.CreateCommand();
      TestLibrarySchema.Apply(command);
      command.CommandText = """
          INSERT INTO source_folders (id, name, root_name, ignores_case, created_at) VALUES
            ('source_nas', 'NAS', 'NAS', 0, '2026-10-31'), ('source_card', 'Card', 'Card', 0, '2026-10-31');
          """;
      command.ExecuteNonQuery();
    }

    public string Path { get; }

    public SqliteConnection Open()
    {
      var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Pooling = false }.ToString());
      connection.Open();
      return connection;
    }

    public void Execute(string sql)
    {
      using var connection = Open();
      using var command = connection.CreateCommand();
      command.CommandText = sql;
      command.ExecuteNonQuery();
    }

    public void Copy(string item, string source, string path)
    {
      using var connection = Open();
      using var command = connection.CreateCommand();
      var at = path.LastIndexOf('/');
      command.CommandText = """
          INSERT OR IGNORE INTO minnex_items (id, canonical_file_copy_id, display_name, created_at, updated_at)
          VALUES ($item, $copy, $path, '2026-10-31', '2026-10-31');
          INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, size, modified_time, first_seen_at, state_changed_at)
          VALUES ($copy, $source, $path, $folder, $name, 'jpg', $item, 'present', 1, 1, '2026-10-31', '2026-10-31');
          """;
      command.Parameters.AddWithValue("$item", item);
      command.Parameters.AddWithValue("$copy", Guid.NewGuid().ToString("N"));
      command.Parameters.AddWithValue("$source", source);
      command.Parameters.AddWithValue("$path", path);
      command.Parameters.AddWithValue("$folder", at < 0 ? string.Empty : path[..at]);
      command.Parameters.AddWithValue("$name", path[(at + 1)..]);
      command.ExecuteNonQuery();
    }

    public IReadOnlyList<string> LeaveOut(string source, string folder)
    {
      using var connection = Open();
      return FolderRules.LeaveOut(connection, source, new[] { folder }).Changed;
    }

    public List<string> Out() => Ids("SELECT minnex_item_id FROM left_out_photos ORDER BY 1;");

    public List<string> Returned() => Ids("SELECT minnex_item_id FROM returned_photos ORDER BY 1;");

    private List<string> Ids(string sql)
    {
      using var connection = Open();
      using var command = connection.CreateCommand();
      command.CommandText = sql;
      using var reader = command.ExecuteReader();
      var ids = new List<string>();
      while (reader.Read())
      {
        ids.Add(reader.GetString(0));
      }

      return ids;
    }

    public void Dispose() => TestFileSystem.DeleteDirectoryWithRetry(root);
  }
}
