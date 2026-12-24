using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;
using NetVips;
using static AiTestSupport;

/// <summary>
/// The ways the sensitivity check fails for a photo, each on a made-up tier: which stored pictures the decoder opens;
/// a tier that cannot be decoded, a tier whose file cannot be reached and a reading that is not a number each fail
/// their photo alone, with a fixed sentence that holds no path; a failed check leaves the photo treated as a sensitive
/// one; a photo whose check cannot work is not asked for again until its tier changes, and a failure that passes is;
/// and a work tells the kinds of failure of each step.
/// </summary>
internal static class SensitivityCheckFailureTests
{
  private const int Readable = 64;
  private const int NotANumber = 65;
  private const int Endless = 66;

  private static void Require(bool condition, string message) => AiTestSupport.Require(condition, message);

  public static void Run()
  {
    TheDecoderOpensEveryKindOfStoredPicture();
    ATierThatCannotBeReadFailsItsPhotoAlone();
    AReadingThatIsNotANumberFailsItsPhotoAlone();
    APhotoWhoseCheckCannotWorkIsNotAskedForAgain();
    AWorkTellsTheKindsOfFailureOfItsSteps();
    Console.WriteLine("Sensitivity check failure tests passed.");
  }

  /// <summary>
  /// A detector that reads the width of a picture: 65 px wide gives no number, 66 px an endless one, every other
  /// width a reading of 0.25.
  /// </summary>
  private static SensitivityReader WidthReader() => new(
      "test-detector",
      "1",
      pixels => new float[] { pixels.Width },
      (inputs, _, _) => inputs.Select(input => (int)input[0] switch
      {
        NotANumber => double.NaN,
        Endless => double.PositiveInfinity,
        _ => 0.25,
      }).ToArray());

  private static AiTestSupport.Stages StagesOf(string databasePath, ModelRuntime runtime)
  {
    Execute(databasePath, "INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES ('sensitive.enabled', 'true', 'c_test', '2026-01-01T00:00:00.000Z');");
    return new(databasePath, runtime, new MissingSetup(), new ImageReadingVocabularies(ImageVocabulary.LoadDefault(), SensitivePolicy.LoadDefault(), () => null), detectorInstalled: () => true);
  }

  private static DetectSensitivityStageExecutor Detector(string databasePath, ModelRuntime runtime, AiTestSupport.Stages stages) =>
      new(databasePath, runtime, stages.Sensitivity, new AiChangePublisher(() => stages.Sink), () => Now, _ => WidthReader());

  /// <summary>Points the medium tier of <paramref name="id"/> at <paramref name="path"/>, which need not be a picture or be there.</summary>
  private static void PointTier(string databasePath, string id, string path) =>
      Execute(databasePath, "UPDATE thumbnail_artifacts SET file_path = $path WHERE revision_id = $id AND size_tier = 'medium';", ("$path", path), ("$id", id));

  /// <summary>
  /// CMYK, 16-bit, grey, grey with alpha, RGB with alpha, animated and large stored pictures are all decoded to
  /// 8-bit RGB pixels of their own size: none of them is a way the check fails.
  /// </summary>
  private static void TheDecoderOpensEveryKindOfStoredPicture()
  {
    var folder = Path.Combine(Path.GetTempPath(), "minnex.photos", "check-failure-pictures", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    try
    {
      var pictures = new List<(string Name, string Path, int Width, int Height)>();
      void Save(string name, int width, int height, Func<Image, Image> shape, Action<Image, string> save)
      {
        var path = Path.Combine(folder, name);
        using var grey = (Image.Black(width, height) + 120).Cast(Enums.BandFormat.Uchar);
        using var shaped = shape(grey);
        save(shaped, path);
        pictures.Add((name, path, width, height));
      }

      Save("cmyk.jpg", 40, 30, grey => grey.Bandjoin(grey, grey, grey).Copy(interpretation: Enums.Interpretation.Cmyk), (image, path) => image.Jpegsave(path));
      Save("sixteen-bit.png", 40, 30, grey => (grey.Bandjoin(grey, grey).Cast(Enums.BandFormat.Ushort) * 257).Cast(Enums.BandFormat.Ushort).Copy(interpretation: Enums.Interpretation.Rgb16), (image, path) => image.Pngsave(path));
      Save("grey.jpg", 40, 30, grey => grey.Copy(interpretation: Enums.Interpretation.Bw), (image, path) => image.Jpegsave(path));
      Save("grey-alpha.png", 40, 30, grey => grey.Bandjoin(grey).Copy(interpretation: Enums.Interpretation.Bw), (image, path) => image.Pngsave(path));
      Save("rgb-alpha.png", 40, 30, grey => grey.Bandjoin(grey, grey, grey).Copy(interpretation: Enums.Interpretation.Srgb), (image, path) => image.Pngsave(path));
      Save("large.jpg", 6000, 4000, grey => grey.Bandjoin(grey, grey).Copy(interpretation: Enums.Interpretation.Srgb), (image, path) => image.Jpegsave(path));

      // Three frames of 40 x 30, one under the other, saved as one animated picture: the first frame is the picture.
      var animated = Path.Combine(folder, "animated.gif");
      using (var frames = (Image.Black(40, 90) + 120).Cast(Enums.BandFormat.Uchar))
      using (var rgb = frames.Bandjoin(frames, frames).Copy(interpretation: Enums.Interpretation.Srgb))
      using (var paged = rgb.Mutate(mutable => mutable.Set(GValue.GIntType, "page-height", 30)))
      {
        paged.Gifsave(animated);
      }

      pictures.Add(("animated.gif", animated, 40, 30));
      foreach (var picture in pictures)
      {
        var pixels = PhotoPixels.Decode(picture.Path);
        Require(pixels.Width == picture.Width && pixels.Height == picture.Height && pixels.Data.Length == picture.Width * picture.Height * 3, $"{picture.Name} is decoded to 8-bit RGB pixels of its own size; got {pixels.Width} x {pixels.Height} with {pixels.Data.Length} bytes.");
      }
    }
    finally
    {
      TestFileSystem.DeleteDirectoryWithRetry(folder);
    }
  }

  /// <summary>
  /// A tier that is empty, cut short at its header or not a picture, and a tier whose file or folder is not there,
  /// each fail their own photo with a fixed sentence without a path, stored with the failed read; the other photos of
  /// the batch are read. A photo without a tier is blocked. After the check, a failed photo has no assessment, which
  /// every surface treats as a sensitive photo.
  /// </summary>
  private static void ATierThatCannotBeReadFailsItsPhotoAlone()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    using var runtime = RuntimeWithoutModels(database.Root);
    var tiers = Path.Combine(database.Root, "tiers");
    var good = WriteTier(tiers, "good.jpg", Readable);
    var unreadable = new Dictionary<string, byte[]>(StringComparer.Ordinal)
    {
      ["empty"] = Array.Empty<byte>(),
      ["header"] = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46 },
      ["text"] = "This is not a picture."u8.ToArray(),
    };
    var unreachable = new Dictionary<string, string>(StringComparer.Ordinal)
    {
      ["gone"] = Path.Combine(tiers, "gone.jpg"),
      ["offline"] = Path.Combine(database.Root, "drive-that-is-not-there", "tiers", "offline.jpg"),
    };
    var ids = new[] { "first" }.Concat(unreadable.Keys).Concat(unreachable.Keys).Append("last").ToArray();
    foreach (var id in ids)
    {
      AddItem(database.Path, database.Root, id, good);
    }

    foreach (var (id, bytes) in unreadable)
    {
      var path = Path.Combine(tiers, $"{id}.jpg");
      File.WriteAllBytes(path, bytes);
      PointTier(database.Path, id, path);
    }

    foreach (var (id, path) in unreachable)
    {
      PointTier(database.Path, id, path);
    }

    AddItem(database.Path, database.Root, "untiered", mediumTier: null);
    var stages = StagesOf(database.Path, runtime);
    var results = RunLane(Detector(database.Path, runtime, stages), database.Path, ids.Append("untiered").ToArray());
    Require(results["first"].Success && results["last"].Success, "The photos beside a failed one are read.");
    Require(results["untiered"].BlockedReason == DetectSensitivityStageExecutor.MissingTierReason, "A photo without a tier is blocked.");
    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      foreach (var (id, expected) in unreadable.Keys.Select(id => (id, TierProblems.Unreadable)).Concat(unreachable.Keys.Select(id => (id, TierProblems.Unreachable))))
      {
        var result = results[id];
        Require(!result.Success && result.BlockedReason is null && result.ErrorMessage == expected, $"{id}: the photo fails with \"{expected}\"; got \"{result.ErrorMessage}\".");
        var stored = ImageReadingStore.FindSensitivityDetector(connection, id);
        Require(stored is { IsRead: false, Score: null } && stored.Problem == expected, $"{id}: the failed read is stored with \"{expected}\"; got \"{stored?.Problem}\".");
      }

      Require(ImageReadingStore.FindSensitivityDetector(connection, "first") is { IsRead: true, Score: 0.25 }, "The reading of a photo beside a failed one is stored.");
    }

    Require(!TierProblems.Unreadable.Contains(Path.DirectorySeparatorChar) && !TierProblems.Unreachable.Contains(Path.DirectorySeparatorChar) && !TierProblems.NoNumber.Contains(Path.DirectorySeparatorChar), "No failure sentence holds a path.");

    RunLane(stages.Assess, database.Path, ids);
    var failed = unreadable.Keys.Concat(unreachable.Keys).ToArray();
    using (var read = PipelineSqlite.OpenRead(database.Path))
    {
      var settings = SensitivitySettingsStore.Read(read);
      var rows = ItemSensitivityRow.Find(read, ids);
      foreach (var id in failed)
      {
        Require(rows[id] is { Assessed: false, State: null }, $"{id}: a photo whose check failed has no assessment.");
        Require(ItemSensitivityRow.StateOf(rows[id], settings, null) == SensitivityNames.State(SensitivityVeil.Unchecked), $"{id}: a photo whose check failed has the state of a sensitive photo.");
      }
    }

    // The library keeps a photo whose check failed out of sight while it hides sensitive photos, and not while it shows them.
    foreach (var (display, keptOut) in new[] { (FlaggedDisplay.Hide, 1L), (FlaggedDisplay.Show, 0L) })
    {
      Execute(database.Path, "INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ($key, json_quote($value), 'change_test', '2026-09-29T12:00:00.000Z') ON CONFLICT (key) DO UPDATE SET value = excluded.value;", ("$key", IntentSettings.SensitiveFlagged), ("$value", SensitivityNames.Display(display)));
      foreach (var id in failed)
      {
        Require(Scalar<long>(database.Path, $"SELECT {ShownItems.KeptOut("$id")};", ("$id", id)) == keptOut, $"{id}: while the library's setting for sensitive photos is {display}, a photo whose check failed is {(keptOut == 1 ? "kept out of sight" : "shown")}.");
      }
    }
  }

  /// <summary>
  /// A reading of the detector that is not a number, or is endless, fails its own photo with a fixed sentence, stored
  /// with the failed read; the readings of the other photos of the batch are stored.
  /// </summary>
  private static void AReadingThatIsNotANumberFailsItsPhotoAlone()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    using var runtime = RuntimeWithoutModels(database.Root);
    var tiers = Path.Combine(database.Root, "tiers");
    AddItem(database.Path, database.Root, "first", WriteTier(tiers, "first.jpg", Readable));
    AddItem(database.Path, database.Root, "nan", WriteTier(tiers, "nan.jpg", NotANumber));
    AddItem(database.Path, database.Root, "endless", WriteTier(tiers, "endless.jpg", Endless));
    AddItem(database.Path, database.Root, "last", WriteTier(tiers, "last.jpg", Readable));
    var stages = StagesOf(database.Path, runtime);
    var results = RunLane(Detector(database.Path, runtime, stages), database.Path, "first", "nan", "endless", "last");
    using var connection = PipelineSqlite.OpenRead(database.Path);
    Require(results["first"].Success && results["last"].Success, $"The photos beside a reading that is not a number are read; got \"{results["first"].ErrorMessage}\".");
    Require(ImageReadingStore.FindSensitivityDetector(connection, "first") is { IsRead: true, Score: 0.25 } && ImageReadingStore.FindSensitivityDetector(connection, "last") is { IsRead: true, Score: 0.25 }, "Their readings are stored.");
    foreach (var id in new[] { "nan", "endless" })
    {
      Require(!results[id].Success && results[id].ErrorMessage == TierProblems.NoNumber, $"{id}: the photo fails with \"{TierProblems.NoNumber}\"; got \"{results[id].ErrorMessage}\".");
      Require(ImageReadingStore.FindSensitivityDetector(connection, id) is { IsRead: false, Score: null, Problem: TierProblems.NoNumber }, $"{id}: the failed read is stored with its problem.");
    }
  }

  /// <summary>
  /// After a check, the next engine starts ask for the photo whose tier's file could not be reached and for the photo
  /// that waits for the classifier, and not for the photo whose tier cannot be decoded, the photo whose reading is not
  /// a number or the photo without a tier. Once such a photo has a new tier it is asked for.
  /// </summary>
  private static void APhotoWhoseCheckCannotWorkIsNotAskedForAgain()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    using var runtime = RuntimeWithoutModels(database.Root);
    var tiers = Path.Combine(database.Root, "tiers");
    AddItem(database.Path, database.Root, "waits", WriteTier(tiers, "waits.jpg", Readable));
    AddItem(database.Path, database.Root, "broken", WriteTier(tiers, "broken.jpg", Readable));
    AddItem(database.Path, database.Root, "gone", WriteTier(tiers, "gone.jpg", Readable));
    AddItem(database.Path, database.Root, "nan", WriteTier(tiers, "nan.jpg", NotANumber));
    AddItem(database.Path, database.Root, "untiered", mediumTier: null);
    File.WriteAllBytes(Path.Combine(tiers, "broken.jpg"), "This is not a picture."u8.ToArray());
    File.Delete(Path.Combine(tiers, "gone.jpg"));
    var ids = new[] { "waits", "broken", "gone", "nan", "untiered" };
    var stages = StagesOf(database.Path, runtime);
    RunLane(Detector(database.Path, runtime, stages), database.Path, ids);
    RunLane(stages.Assess, database.Path, ids);
    Require(Scalar<long>(database.Path, "SELECT COUNT(*) FROM item_sensitivity WHERE assessed = 0;") == ids.Length, "None of the photos has an assessment.");

    string[] Asked()
    {
      var requests = new EngineDerivationRequests();
      new UncheckedPhotos(database.Path, requests, () => true).Ask();
      return requests.Take(_ => false).SelectMany(batch => batch.MinnexItemIds).Order(StringComparer.Ordinal).ToArray();
    }

    foreach (var start in new[] { "first", "second" })
    {
      var asked = Asked();
      Require(asked.SequenceEqual(new[] { "gone", "waits" }), $"At the {start} start after the check, the photo whose tier's file could not be reached and the photo that waits are asked for, and no photo whose check cannot work; asked for {string.Join(", ", asked)}.");
    }

    // The photos get new tiers: each is asked for again.
    AddTier(database.Path, "broken", ThumbnailTiers.Medium, WriteTier(tiers, "broken-again.jpg", Readable, gray: 60));
    AddTier(database.Path, "nan", ThumbnailTiers.Medium, WriteTier(tiers, "nan-again.jpg", Readable, gray: 80));
    AddTier(database.Path, "untiered", ThumbnailTiers.Medium, WriteTier(tiers, "untiered.jpg", Readable, gray: 100));
    var later = Asked();
    Require(later.SequenceEqual(new[] { "broken", "gone", "nan", "untiered", "waits" }), $"A photo whose tier changed, and a photo that got its tier, are asked for; asked for {string.Join(", ", later)}.");
  }

  /// <summary>
  /// A work whose job checked photos tells, for the step that failed, how many photos failed for each kind of failure,
  /// and its answer holds no path.
  /// </summary>
  private static void AWorkTellsTheKindsOfFailureOfItsSteps()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    using var runtime = RuntimeWithoutModels(database.Root);
    var tiers = Path.Combine(database.Root, "tiers");
    var good = WriteTier(tiers, "good.jpg", Readable);
    AddItem(database.Path, database.Root, "read", good);
    AddItem(database.Path, database.Root, "broken1", WriteTier(tiers, "broken1.jpg", Readable));
    AddItem(database.Path, database.Root, "broken2", WriteTier(tiers, "broken2.jpg", Readable));
    AddItem(database.Path, database.Root, "gone", WriteTier(tiers, "gone.jpg", Readable));
    AddItem(database.Path, database.Root, "nan", WriteTier(tiers, "nan.jpg", NotANumber));
    File.WriteAllBytes(Path.Combine(tiers, "broken1.jpg"), "This is not a picture."u8.ToArray());
    File.WriteAllBytes(Path.Combine(tiers, "broken2.jpg"), Array.Empty<byte>());
    File.Delete(Path.Combine(tiers, "gone.jpg"));
    var ids = new[] { "read", "broken1", "broken2", "gone", "nan" };

    var stages = StagesOf(database.Path, runtime);
    var registry = new InMemoryStageRegistry(new[] { AiFastPathTests.TierSource(), AiStages.CreateDetectSensitivityContract() });
    var work = JsonDocument.Parse("{\"work\": {\"workId\": \"work_check\", \"wholeLibrary\": false, \"marker\": false, \"reasons\": []}}").RootElement.Clone();
    new PipelineJobCreationService(database.Path, registry, jobIdFactory: () => "job_check").Create(new PipelineJobCreationRequest(
        PipelineJobType.Enrichment,
        "Check",
        registry.ListStages().Select(stage => stage.StageId).ToArray(),
        ParallelismConfig: new PipelineParallelismConfig(SubtaskSlots: 8),
        JobParams: work,
        SeedItems: ids.Select(id => new PipelineSeedItem(MinnexItemId: id)).ToArray()));
    new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(8, LaneBudget: 8),
        executorRegistry: new StageExecutorRegistry(new IPipelineStageExecutor[] { new AiFastPathTests.TierSourceExecutor(good), Detector(database.Path, runtime, stages) })).Tick();
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_check';") == "completed_with_errors", "The job of the check ends with errors.");

    var detail = new EngineWork(database.Path, new EngineWorkPhotos(database.Path)).Detail("work_check", Array.Empty<EngineRequestPending>(), new Dictionary<string, string>())!;
    var step = detail["steps"]!.AsArray().Single(entry => entry!["stageId"]!.GetValue<string>() == AiStages.DetectSensitivityStageId.Value)!;
    Require(step["failed"]!.GetValue<long>() == 4, $"The step of the detector counts its four failed photos; got {step["failed"]}.");
    var kinds = step["failures"]?.AsArray().Select(entry => $"{entry!["kind"]!.GetValue<string>()}={entry["items"]!.GetValue<long>()}").ToArray() ?? Array.Empty<string>();
    Require(kinds.SequenceEqual(new[] { $"{StepFailureKinds.PreviewUnreadable}=2", $"{StepFailureKinds.NoReading}=1", $"{StepFailureKinds.PreviewUnreachable}=1" }), $"The step tells its kinds of failure, the most photos first; got {string.Join(", ", kinds)}.");
    var source = detail["steps"]!.AsArray().Single(entry => entry!["stageId"]!.GetValue<string>() != AiStages.DetectSensitivityStageId.Value)!;
    Require(source["failures"] is null, "A step without failed photos tells no kinds of failure.");
    var answer = detail.ToJsonString();
    Require(!answer.Contains(".jpg", StringComparison.Ordinal) && !answer.Contains(Path.GetFileName(database.Root), StringComparison.Ordinal), "The answer of the work holds no path.");
  }
}
