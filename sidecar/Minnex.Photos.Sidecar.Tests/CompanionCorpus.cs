/// <summary>
/// The public test files of the companion file tests: real photos of the standard and extended-formats corpora, and the
/// files beside a photo that the metadata reader takes values from (XMP, Takeout JSON, an XML plist, an osxphotos record).
/// </summary>
internal static class CompanionCorpus
{
  public static string JpegA(string repoRoot) => Corpus(repoRoot, "standard/photos/coco_2017/val2017/000000540502.jpg");

  public static string JpegB(string repoRoot) => Corpus(repoRoot, "standard/photos/coco_2017/val2017/000000350148.jpg");

  /// <summary>The Sony RAW of the extended-formats corpus, the source of <see cref="PlantCameraJpeg"/>.</summary>
  public static string SonyRaw(string repoRoot) => Corpus(repoRoot, "extended-formats/photos/raw_pixls_us/Sony/ILCE-7S/DSC04126.ARW");

  public static string Dng(string repoRoot) => Corpus(repoRoot, "extended-formats/photos/raw_pixls_us/Apple/iPhone 12 Pro/IMG_1361.DNG");

  /// <summary>An XMP file whose title is <c>Test Image</c>, 488 bytes.</summary>
  public static string Xmp(string repoRoot) => Corpus(repoRoot, "extended-formats/photos/minnex_fixtures/sidecars/underwater_bmx.xmp");

  public static string TakeoutJson(string repoRoot) => Corpus(repoRoot, "extended-formats/photos/minnex_fixtures/sidecars/underwater_bmx.takeout.json");

  /// <summary>An XML plist, used under the names <c>.aae</c> and <c>.plist</c>.</summary>
  public static string ApplePlist(string repoRoot) => Corpus(repoRoot, "extended-formats/photos/minnex_fixtures/sidecars/example.aae");

  public static string OsxphotosRecord(string repoRoot) =>
      Path.Combine(repoRoot, "sidecar", "Minnex.Photos.Sidecar.Tests", "Fixtures", "osxphotos", "real-26.1", "wedding.jpg.osxphotos.json");

  /// <summary>Skips the group when either corpus of these files is not there.</summary>
  public static void Require(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "standard");
    TestResources.RequireCorpus(repoRoot, "extended-formats");
  }

  /// <summary>
  /// A folder with a photo of its own, Picasa's originals in two letter cases (the first with the hidden attribute on
  /// Windows), another hidden folder and two Lightroom preview folders.
  /// </summary>
  public static void PlantStores(string repoRoot, string folder)
  {
    Copy(JpegA(repoRoot), folder, "root.jpg");
    Copy(JpegB(repoRoot), folder, "Album/.picasaoriginals/a.jpg");
    PlantCameraJpeg(repoRoot, folder, "Other/.PicasaOriginals/c.jpg");
    Copy(JpegA(repoRoot), folder, ".other/b.jpg");
    Copy(JpegB(repoRoot), folder, "Cat Previews.lrdata/x/y.jpg");
    Copy(Dng(repoRoot), folder, "Cat Smart Previews.lrdata/z.dng");
    Hide(Path.Combine(folder, "Album", ".picasaoriginals"));
  }

  /// <summary>Copies a test file to a path below <paramref name="folder"/>; returns the new file's path.</summary>
  public static string Copy(string source, string folder, string relativePath)
  {
    var target = Target(folder, relativePath);
    File.Copy(source, target);
    return target;
  }

  /// <summary>
  /// Writes the JPEG the camera wrote with <see cref="SonyRaw"/> to a path below <paramref name="folder"/>, from the
  /// preview the RAW holds, as the corpus derives it; returns the new file's path. Skips the group without exiftool.
  /// </summary>
  public static string PlantCameraJpeg(string repoRoot, string folder, string relativePath)
  {
    var target = Target(folder, relativePath);
    PlantedFolder.WriteCameraJpeg(SonyRaw(repoRoot), target);
    return target;
  }

  private static string Target(string folder, string relativePath)
  {
    var target = Path.Combine(folder, relativePath.Replace('/', Path.DirectorySeparatorChar));
    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
    return target;
  }

  /// <summary>Sets the hidden attribute on a folder on Windows, where a folder has one.</summary>
  public static void Hide(string folder)
  {
    if (OperatingSystem.IsWindows())
    {
      var info = new DirectoryInfo(folder);
      info.Attributes |= FileAttributes.Hidden;
    }
  }

  /// <summary>Appends one space to a file and sets its time one minute later: a changed file beside a photo.</summary>
  public static void Touch(string path)
  {
    var time = File.GetLastWriteTimeUtc(path);
    File.AppendAllText(path, " ");
    File.SetLastWriteTimeUtc(path, time.AddMinutes(1));
  }

  private static string Corpus(string repoRoot, string relativePath) =>
      Path.Combine(repoRoot, "testdata", "corpora", relativePath.Replace('/', Path.DirectorySeparatorChar));
}
