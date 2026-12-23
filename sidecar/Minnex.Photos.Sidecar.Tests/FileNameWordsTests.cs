using Minnex.Photos.Sidecar;

/// <summary>
/// The own name, the words a person wrote and the counter of file names. The expected values were
/// computed with the reference rules of Tidy's name words, own name and counter.
/// </summary>
internal static class FileNameWordsTests
{
  public static void Run()
  {
    OwnNamesWordsAndCountersFollowTheReferenceRules();
    TheOwnNameOfAPhotoIsItsFileName();
    TheBoilerplateListIsData();
    Console.WriteLine("File name words tests passed.");
  }

  private static void OwnNamesWordsAndCountersFollowTheReferenceRules()
  {
    var cases = new (string Path, string Own, string Words, double? Counter)[]
    {
      ("IMG_1234.JPG", "IMG_1234", "", 1234),
      ("2002-July-28_16-00-00.777_1092x1596_046-Bryllaup_ved_alteret-edited.jpg", "046-Bryllaup_ved_alteret-edited", "Bryllaup ved alteret", 46),
      ("Swimming clear bay after Aigina.jpg", "Swimming clear bay after Aigina", "Swimming clear bay after Aigina", null),
      ("Geo-Oslo Norway_trip_to_Bergen.jpg", "Geo-Oslo Norway_trip_to_Bergen", "trip Bergen", null),
      ("cfac tfcvhw.jpg", "cfac tfcvhw", "", null),
      ("MyHolidayInRome2019.png", "MyHolidayInRome2019", "Holiday Rome", 2019),
      ("DSC_0001 (2).JPG", "DSC_0001 (2)", "", 1),
      ("Skjermbilde 2021-03-04 kl. 12.33.45.png", "Skjermbilde 2021-03-04 kl. 12.33.45", "", 45),
      ("WhatsApp Image 2020-01-01 at 10.00.00.jpeg", "WhatsApp Image 2020-01-01 at 10.00.00", "Whats", 0),
      ("Påskefjellet_hytta.jpg", "Påskefjellet_hytta", "Påskefjellet hytta", null),
      ("rhythm.jpg", "rhythm", "", null),
      ("NYC_skyline.jpg", "NYC_skyline", "skyline", null),
      ("PXL_20230405_123456789.jpg", "PXL_20230405_123456789", "", 123456789),
      ("Mamma og pappa.HEIC", "Mamma og pappa", "Mamma pappa", null),
      ("photo.jpg", "photo", "", null),
      (".hidden", "", "", null),
      ("folder/sub/Tur til Galdhøpiggen 2015 (kopi).jpg", "Tur til Galdhøpiggen 2015 (kopi)", "Tur til Galdhøpiggen", 2015),
      ("Sommer i Åre.tar.gz", "Sommer i Åre.tar", "Sommer Åre tar", null),
      ("ÆrlighetVarer lengst.jpg", "ÆrlighetVarer lengst", "Ærlighet Varer", null),
      ("noext", "noext", "noext", null),
    };
    foreach (var (path, own, words, counter) in cases)
    {
      var actualOwn = FileNameWords.OwnName(path);
      Require(actualOwn == own, $"The own name of '{path}' is '{own}'; got '{actualOwn}'.");
      var actualWords = FileNameWords.Words(actualOwn);
      Require(actualWords == words, $"The words of '{own}' are '{words}'; got '{actualWords}'.");
      var actualCounter = FileNameWords.Counter(actualOwn);
      Require(actualCounter == counter, $"The counter of '{own}' is {counter?.ToString() ?? "none"}; got {actualCounter?.ToString() ?? "none"}.");
    }
  }

  private static void TheOwnNameOfAPhotoIsItsFileName()
  {
    Require(
        FileNameWords.OwnNameOf("2019-July-4_12-30-05_4000x3000_Swimming clear bay") == "Swimming clear bay",
        $"OwnNameOf strips the old tool prefix; got '{FileNameWords.OwnNameOf("2019-July-4_12-30-05_4000x3000_Swimming clear bay")}'.");
    Require(
        FileNameWords.OwnNameOf("IMG.2019.01") == "IMG.2019.01",
        $"OwnNameOf keeps dots inside a stored file name; got '{FileNameWords.OwnNameOf("IMG.2019.01")}'.");
    Require(
        FileNameWords.OwnNameOf(null) == string.Empty,
        $"OwnNameOf(null) returns empty string; got '{FileNameWords.OwnNameOf(null)}'.");
  }

  private static void TheBoilerplateListIsData()
  {
    // Month names in Norwegian and English, copy marks and app names come from the word list.
    Require(FileNameWords.Words("desember_kopi_Instagram_Snapchat") == string.Empty, "Months, copy marks and apps are boilerplate.");
    Require(FileNameWords.Words("desember_Julebord") == "Julebord", "A word next to a month stays.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
