/// <summary>
/// Once per photo after the merge: place names and weather run once per photo, after the photo's
/// merged values (its date and place from all its files), never once per copy.
/// </summary>
internal static class PlaceAfterMergeTests
{
  private static readonly string[] PlaceSteps = { "name_places", "weather_from_cache", "fetch_weather" };

  /// <summary>
  /// In the copies import, the place naming and weather steps work at most once for each photo whatever the number of
  /// its files, and once for each new photo with a place; and while the import runs no step works on a photo that has
  /// no merged values yet.
  /// </summary>
  public static void PlaceNamesAndWeatherRunOncePerPhotoAfterItsMergedValues(CopiesImport run)
  {
    var final = run.Final;
    string? FileOf(PlantedFile file) => final.FileOfPath.TryGetValue(EngineImportLibrary.PathKey(file.Path), out var id) ? id : null;
    var steps = PlaceSteps.Where(run.Stages.Contains).ToArray();
    var problems = new List<string>();
    if (steps.Length == 0)
    {
      problems.Add($"the import names no places and reads no weather; its steps are {string.Join(", ", run.Stages)}");
    }

    foreach (var step in steps)
    {
      var wrong = new List<string>();
      foreach (var photo in run.PhotosOfImport)
      {
        var files = run.Import.Where(file => file.Photo == photo).Select(FileOf).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var work = final.WorkOf(step).Count(item => item.DidWork && item.FileCopyId is { } copy && files.Contains(copy));
        var placed = final.PhotoOf(run.PhotoFile(photo)) is { } id && final.Photos.TryGetValue(id, out var held) && held.HasPlace;
        if (work > 1 || (run.IsNew(photo) && placed && work != 1))
        {
          wrong.Add($"{run.Name(run.PhotoFile(photo))} {work}x");
        }
      }

      if (wrong.Count > 0)
      {
        problems.Add($"{step} did not work once per photo for {wrong.Count} photos ({string.Join(", ", wrong)})");
      }

      var before = new SortedDictionary<string, double>(StringComparer.Ordinal);
      foreach (var sample in run.Samples)
      {
        // A file copy the step left to its photo, with a row that says it skipped it, is no work on it.
        foreach (var item in sample.Database.WorkOf(step).Where(item => item.State is "active" or "completed" or "failed" && !item.Skipped && item.FileCopyId is not null))
        {
          if (sample.Database.PhotoOfFile.TryGetValue(item.FileCopyId!, out var id) && sample.Database.Photos.TryGetValue(id, out var held) && !held.Merged)
          {
            var file = run.Import.FirstOrDefault(planted => FileOf(planted) == item.FileCopyId);
            before.TryAdd(file is null ? item.FileCopyId! : run.Name(file), sample.Seconds);
          }
        }
      }

      if (before.Count > 0)
      {
        problems.Add($"{step} worked on {before.Count} files before their photo had merged values ({string.Join(", ", before.Select(entry => $"{entry.Key} at {entry.Value:F1} s"))})");
      }
    }

    Require(problems.Count == 0, $"Once per photo after the merge: place names and weather run once per photo after its merged date and place, never per copy; {string.Join("; ", problems)}.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
