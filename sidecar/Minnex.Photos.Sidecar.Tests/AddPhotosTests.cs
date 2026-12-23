using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

/// <summary>The import of the Add photos sheet: every stage this computer can run, and only those.</summary>
internal static class AddPhotosTests
{
  public static void Run()
  {
    AnImportRunsEveryStageThisComputerCanRunAndAsksTheInternetOnlyWhenAllowed();
    AStageThatCannotRunLeavesOutTheStagesThatNeedIt();
    AnImportIsNamedByItsFolders();
    HowHardTheComputerWorksPicksAProfile();
    ARouteIsDrawnWithFewPointsFromItsFirstToItsLast();
    ALookThatHitsItsLimitTellsWhatItFoundSoFar();
    ALookCountsTheAddedPhotoAndVideoExtensionsByKind();
    WhatTheLibraryAlreadyHasOfAFolderIsFoundThroughTheIndexOfPaths();
  }

  private static void WhatTheLibraryAlreadyHasOfAFolderIsFoundThroughTheIndexOfPaths()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    using var connection = PipelineSqlite.OpenRead(database.Path);
    foreach (var (sql, key) in new[] { (AddPhotosEndpoints.AlreadyHereBelow, "2019/summer"), (AddPhotosEndpoints.AlreadyHereInAll, null) })
    {
      using var command = connection.CreateCommand();
      command.CommandText = "EXPLAIN QUERY PLAN " + sql;
      command.Parameters.AddWithValue("$folder", "source_folder_x");
      if (key is not null)
      {
        command.Parameters.AddWithValue("$key", key);
      }

      var plan = new List<string>();
      using (var reader = command.ExecuteReader())
      {
        while (reader.Read())
        {
          plan.Add(reader.GetString(3));
        }
      }

      Require(
          plan.All(step => !step.StartsWith("SCAN", StringComparison.Ordinal))
          && plan.Any(step => step.Contains("idx_file_copies_present_path", StringComparison.Ordinal) || step.Contains("idx_file_copies_folder_state_item", StringComparison.Ordinal)),
          $"Counting the files of a folder reads the index of paths or folder copies, not every copy; got {string.Join("; ", plan)}.");
    }
  }

  private static void ALookThatHitsItsLimitTellsWhatItFoundSoFar()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var folder = Directory.CreateDirectory(Path.Combine(database.Root, "wide")).FullName;
    for (var index = 0; index < 30; index++)
    {
      File.WriteAllBytes(Path.Combine(folder, $"IMG_{index:000}.jpg"), new byte[100]);
    }

    var catalog = MediaFormatCatalog.CreateDefault();
    var whole = AddPhotosEndpoints.Look(folder, database.Path, catalog, CancellationToken.None);
    Require(whole.Photos == 30 && !whole.Partial, "A folder within the limits is looked through whole.");
    var partial = AddPhotosEndpoints.Look(folder, database.Path, catalog, CancellationToken.None, mostFiles: 10);
    Require(partial.Partial && partial.Photos > 0 && partial.Photos <= 10, $"A look that reaches its limit of files says it is partial, with no more than it went through; got {partial.Photos}.");
    var late = AddPhotosEndpoints.Look(folder, database.Path, catalog, CancellationToken.None, budget: TimeSpan.Zero);
    Require(late.Partial && late.Photos == 0, "A look with no time left tells nothing it did not find.");
  }

  private static void ALookCountsTheAddedPhotoAndVideoExtensionsByKind()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var folder = Directory.CreateDirectory(Path.Combine(database.Root, "extended-look")).FullName;
    var photoExtensions = new[] { "jfif", "hif", "mpo", "jps", "crm", "mef", "arq", "pspimage" };
    var videoExtensions = new[] { "mp4v", "mpeg", "m2t", "tod", "mod", "dat", "dv", "dif", "lrf", "insv", "360" };
    foreach (var extension in photoExtensions.Concat(videoExtensions))
    {
      File.WriteAllBytes(Path.Combine(folder, $"sample.{extension}"), new byte[128]);
    }

    var catalog = MediaFormatCatalog.CreateDefault();
    var look = AddPhotosEndpoints.Look(folder, database.Path, catalog, CancellationToken.None);
    Require(
        look.Photos == 8 && look.Videos == 11 && !look.Partial,
        $"Folder look should count the 8 photo extensions and 11 video extensions; got {look.Photos} photos and {look.Videos} videos.");
  }

  private static void ARouteIsDrawnWithFewPointsFromItsFirstToItsLast()
  {
    var few = Minnex.Photos.Sidecar.Stories.ImportTracks.Thin(5, 40).ToArray();
    Require(few.SequenceEqual(new[] { 0, 1, 2, 3, 4 }), "A short route keeps every point.");
    var many = Minnex.Photos.Sidecar.Stories.ImportTracks.Thin(1000, 40).ToArray();
    Require(many.Length == 40 && many[0] == 0 && many[^1] == 999 && many.Zip(many.Skip(1)).All(pair => pair.First < pair.Second), "A long route keeps 40 points in order, its first and last among them.");
  }

  private static void HowHardTheComputerWorksPicksAProfile()
  {
    Require(AddPhotosEndpoints.ProfileOf("gently") == "safe" && AddPhotosEndpoints.ProfileOf("Normal") == "standard" && AddPhotosEndpoints.ProfileOf("fast") == "full", "Each speed has its profile.");
    Require(AddPhotosEndpoints.ProfileOf(null) == "standard", "Without a word, the computer works as usual.");
    Require(AddPhotosEndpoints.ProfileOf("max") is null, "A word the sheet never sends is refused.");
    Require(AddPhotosEndpoints.SpeedOf("safe") == "gently" && AddPhotosEndpoints.SpeedOf("standard") == "normal" && AddPhotosEndpoints.SpeedOf("full") == "fast" && AddPhotosEndpoints.SpeedOf("max") == "fast", "Each profile maps back to its plain speed word.");
    Require(AddPhotosEndpoints.SpeedOf(null) == "normal", "Missing profile maps to normal.");
  }

  private static void AnImportRunsEveryStageThisComputerCanRunAndAsksTheInternetOnlyWhenAllowed()
  {
    var registry = PipelineReferenceStages.CreateProductionRegistry();
    var (offline, gates) = AddPhotosEndpoints.Everything(registry, new Availability(), online: false);
    var (online, _) = AddPhotosEndpoints.Everything(registry, new Availability(), online: true);
    var names = offline.Select(stage => stage.Value).ToHashSet();

    Require(!names.Contains("fetch_weather") && online.Any(stage => stage.Value == "fetch_weather"), "Only an import allowed online asks for the weather.");
    Require(registry.ListStages().Where(stage => stage.Category == StageCategory.ExternalEnrichment).All(stage => !names.Contains(stage.StageId.Value)), "No stage that asks the internet runs offline.");
    foreach (var stage in new[] { "discovery", "metadata_extraction", "generate_thumbnails", "detect_faces", "read_image", "read_text", "name_places", "find_trips", "merge_timeline" })
    {
      Require(names.Contains(stage), $"An import that does everything runs {stage}.");
    }

    Require(!names.Contains("read_tracks") && !names.Contains("merge_workouts"), "The workout stages belong to the workout job the import starts, not to the photos.");
    Require(!names.Contains("read_locations"), "Reading location histories belongs to the location job the import starts, not to the photos.");
    Require(!names.Contains("store_library_paths"), "Storing the paths of the library's previews is the engine's own sweep for a library made before, not an import's.");
    Require(!names.Contains("write_export"), "Writing an export belongs to an export job, not to an import.");
    Require(!names.Contains("choose_visual_copy"), "Choosing the file that shows a photo belongs to the user's choice, not to an import.");
    Require(gates.Any(gate => gate.Value == "timeline_input"), "The optional gates of the chosen stages are open.");
  }

  private static void AStageThatCannotRunLeavesOutTheStagesThatNeedIt()
  {
    var registry = PipelineReferenceStages.CreateProductionRegistry();
    var (stages, _) = AddPhotosEndpoints.Everything(registry, new Availability("embed_image"), online: false);
    var names = stages.Select(stage => stage.Value).ToHashSet();
    Require(!names.Contains("embed_image") && !names.Contains("read_image"), "Without image embeddings, what reads them cannot run.");
    Require(names.Contains("generate_thumbnails") && names.Contains("detect_faces"), "The stages that need nothing of it still run.");
  }

  private static void AnImportIsNamedByItsFolders()
  {
    var root = Path.GetTempPath();
    Require(AddPhotosEndpoints.ImportName(new[] { Path.Combine(root, "Family archive") }) == "Family archive", "One folder names the import.");
    Require(AddPhotosEndpoints.ImportName(new[] { Path.Combine(root, "A"), Path.Combine(root, "B") }) == "A and B", "Two folders are both named.");
    Require(AddPhotosEndpoints.ImportName(new[] { Path.Combine(root, "A"), Path.Combine(root, "B"), Path.Combine(root, "C") }) == "A and 2 more", "More folders are counted.");
  }

  private sealed class Availability(params string[] missing) : IStageAvailabilityProvider
  {
    public StageAvailabilityStatus GetAvailability(StageId stageId) =>
        missing.Contains(stageId.Value) ? new StageAvailabilityStatus(false, "not on this computer") : StageAvailabilityStatus.AvailableStatus;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
