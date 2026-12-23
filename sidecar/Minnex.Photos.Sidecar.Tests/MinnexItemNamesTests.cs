using Minnex.Photos.Sidecar;

/// <summary>
/// The parts of a file name and folder a photo's name and folder are chosen by: the name without its extension,
/// rename markers (numbered suffix, copy prefix, sync-service names), sync-service root removal, and folder kinds.
/// </summary>
internal static class MinnexItemNamesTests
{
  public static void Run()
  {
    TheStemIsTheNameWithoutItsLastExtension();
    OnlyANumberInBracketsAtTheEndOrACopyPrefixIsARenameMarker();
    ASyncServiceNameIsARenameMarker();
    EachFolderHasAKind();
    ASyncServiceRootIsRemoved();
    Console.WriteLine("Minnex item name tests passed.");
  }

  private static void TheStemIsTheNameWithoutItsLastExtension()
  {
    Require(MinnexItemFileName.Stem("a/b.c.jpg") == "b.c", "Only the last extension is cut, and the folder is not part of the name.");
    Require(MinnexItemFileName.Stem(".hidden") == ".hidden", "A name that starts with its only dot keeps it.");
    Require(MinnexItemFileName.Stem("README") == "README", "A name without a dot stays whole.");
    Require(MinnexItemFolder.FolderOf("Trips/2019 Rome/a.jpg") == "Trips/2019 Rome" && MinnexItemFolder.FolderOf("a.jpg") == string.Empty, "The folder is the path without the name, '' at the root.");
  }

  private static void OnlyANumberInBracketsAtTheEndOrACopyPrefixIsARenameMarker()
  {
    foreach (var stem in new[] { "IMG_1234 (1)", "IMG_1234(12)" })
    {
      Require(MinnexItemFileName.MarkerOf(stem) == RenameMarker.NumberedSuffix, $"'{stem}' has a numbered suffix.");
    }

    foreach (var stem in new[] { "Copy of IMG_1234", "copy of x" })
    {
      Require(MinnexItemFileName.MarkerOf(stem) == RenameMarker.CopyPrefix, $"'{stem}' has a copy prefix.");
    }

    foreach (var stem in new[] { "IMG_1234", "Copy", "Copy of ", "(1)", "IMG (1) b", "Photo (a)" })
    {
      Require(MinnexItemFileName.MarkerOf(stem) is null, $"'{stem}' has no rename marker; got {MinnexItemFileName.MarkerOf(stem)}.");
    }
  }

  private static void ASyncServiceNameIsARenameMarker()
  {
    var samplesByEntry = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
      ["dropbox"] = ["2019-06-15 14.32.10", "2019-06-15 14.32.10-1"],
      ["onedrive-ios"] = ["20190615_143210123_iOS"],
      ["nextcloud-ios"] = ["19-06-15 14-32-10", "Photo 19-06-15 14-32-10"],
      ["takeout-counter"] = ["12-2019-06-15_14-32-10"],
      ["sync-utc-suffix"] = ["000123 (2019_06_15 14_32_10 UTC)"],
    };

    Require(
        SyncServiceNames.EntryIds.Count == samplesByEntry.Count
        && SyncServiceNames.EntryIds.All(samplesByEntry.ContainsKey),
        $"Every sync-service catalog entry is covered: {string.Join(", ", SyncServiceNames.EntryIds)}.");

    foreach (var (entryId, stems) in samplesByEntry)
    {
      var pattern = PathDateCatalog.Get(entryId).Name!;
      foreach (var stem in stems)
      {
        Require(pattern.IsMatch(stem), $"Sample '{stem}' matches catalog entry '{entryId}'.");
        Require(
            MinnexItemFileName.MarkerOf(stem) == RenameMarker.SyncServiceName,
            $"'{stem}' ({entryId}) is a sync-service rename marker; got {MinnexItemFileName.MarkerOf(stem)}.");
      }
    }

    foreach (var stem in new[] { "IMG_3001", "20190615_143210", "Screenshot 2019-06-15 14.32.10" })
    {
      Require(
          MinnexItemFileName.MarkerOf(stem) is null,
          $"'{stem}' is not a rename marker; got {MinnexItemFileName.MarkerOf(stem)}.");
    }

    Require(MinnexItemFileName.MarkerOf("Copy of IMG_1234") == RenameMarker.CopyPrefix, "Copy of IMG_1234 keeps CopyPrefix.");
    Require(MinnexItemFileName.MarkerOf("IMG_1234 (1)") == RenameMarker.NumberedSuffix, "IMG_1234 (1) keeps NumberedSuffix.");
  }

  private static void EachFolderHasAKind()
  {
    Require(MinnexItemFolder.KindOf(string.Empty) == FolderKind.Root, "The empty folder is Root.");

    foreach (var folder in new[]
    {
      "Rome trip",
      "Trips/Rome",
      "2019 Rome",
      "Rome 2019-06-15",
      "15 Jun 2019 Rome",
      "2019-06 Rome",
      "2019/06/15 Rome",
      "2019-02-30",
      "2019/06 July",
      "Album/15",
      "Album/06",
      "Masters/Rome/Trip/Day/20190615-143200",
    })
    {
      Require(
          MinnexItemFolder.KindOf(folder) == FolderKind.OwnName,
          $"'{folder}' has kind OwnName; got {MinnexItemFolder.KindOf(folder)}.");
    }

    foreach (var folder in new[]
    {
      "2019",
      "2019-06-15",
      "20190615",
      "15.06.2019",
      "15 Jun 2019",
      "Jun 15, 2019",
      "2019-06",
      "April 2019",
      "april 2019",
      "2019/06",
      "2019/june",
      "2019/06/15",
      "Trips/2019/06/15",
    })
    {
      Require(
          MinnexItemFolder.KindOf(folder) == FolderKind.DateOnly,
          $"'{folder}' has kind DateOnly; got {MinnexItemFolder.KindOf(folder)}.");
    }

    foreach (var folder in new[]
    {
      "DCIM",
      "DCIM/100CANON",
      "100_PANA",
      "Rome/Originals",
      "Masters/2019/06/15/20190615-143200",
      "Photo Library.photoslibrary/Masters/2019/06/15/20190615-143200",
    })
    {
      Require(
          MinnexItemFolder.KindOf(folder) == FolderKind.ToolGiven,
          $"'{folder}' has kind ToolGiven; got {MinnexItemFolder.KindOf(folder)}.");
    }
  }

  private static void ASyncServiceRootIsRemoved()
  {
    foreach (var entry in SyncServiceRoots.Roots)
    {
      var root = string.Join('/', entry);
      Require(
          SyncServiceRoots.WithoutRoot(root) == (string.Empty, root),
          $"WithoutRoot('{root}') gives ('', '{root}'); got {SyncServiceRoots.WithoutRoot(root)}.");
      Require(
          SyncServiceRoots.WithoutRoot($"{root}/Rome trip") == ("Rome trip", root),
          $"WithoutRoot('{root}/Rome trip') gives ('Rome trip', '{root}'); got {SyncServiceRoots.WithoutRoot($"{root}/Rome trip")}.");
      Require(
          SyncServiceRoots.WithoutRoot($"Backup/{root}/Rome trip") == ("Backup/Rome trip", root),
          $"WithoutRoot('Backup/{root}/Rome trip') gives ('Backup/Rome trip', '{root}'); got {SyncServiceRoots.WithoutRoot($"Backup/{root}/Rome trip")}.");

      var lower = root.ToLowerInvariant();
      var upper = root.ToUpperInvariant();
      Require(
          SyncServiceRoots.WithoutRoot($"{lower}/Rome trip") == ("Rome trip", lower),
          $"Lowercase root '{lower}' is removed; got {SyncServiceRoots.WithoutRoot($"{lower}/Rome trip")}.");
      Require(
          SyncServiceRoots.WithoutRoot($"Backup/{upper}/Rome trip") == ("Backup/Rome trip", upper),
          $"Uppercase root '{upper}' is removed at depth; got {SyncServiceRoots.WithoutRoot($"Backup/{upper}/Rome trip")}.");
    }

    Require(
        SyncServiceRoots.WithoutRoot("Rome trip") == ("Rome trip", null),
        $"WithoutRoot('Rome trip') leaves it unchanged; got {SyncServiceRoots.WithoutRoot("Rome trip")}.");
    Require(
        SyncServiceRoots.WithoutRoot(string.Empty) == (string.Empty, null),
        $"WithoutRoot('') leaves root unchanged; got {SyncServiceRoots.WithoutRoot(string.Empty)}.");
    Require(
        SyncServiceRoots.WithoutRoot("Dropbox/Camera Uploads/Rome trip") == ("Rome trip", "Dropbox/Camera Uploads"),
        $"Dropbox/Camera Uploads removes both levels together; got {SyncServiceRoots.WithoutRoot("Dropbox/Camera Uploads/Rome trip")}.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
