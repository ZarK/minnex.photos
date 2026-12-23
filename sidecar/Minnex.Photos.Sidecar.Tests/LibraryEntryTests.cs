/// <summary>
/// The library entry gate: a photo enters the Library only when its own steps are done: its preview,
/// merged date and place, sensitivity check, and faces, tags, text and colours done or failed. It enters right after
/// them, photo by photo, never waiting for the rest of the import, and a failed optional step never holds it back.
/// Until it entered it counts nowhere in the Library.
/// </summary>
internal static class LibraryEntryTests
{
  /// <summary>The optional steps of a photo's own: each must be done or have failed before the photo enters.</summary>
  private static readonly (string Stage, string Name)[] OwnSteps =
  {
    ("detect_faces", "faces"), ("read_image", "tags"), ("read_text", "text"), ("analyze_color", "colours"),
  };

  /// <summary>How soon after its own steps are done a photo is in the Library.</summary>
  private static readonly TimeSpan RightAfter = TimeSpan.FromSeconds(5);

  /// <summary>
  /// While the copies import runs, the Library (its grid and its count) shows a new photo only once its own steps are
  /// done, shows it within five seconds of that, counts no photo before, and lets photos in one by one: the first is
  /// in before the last has its steps done.
  /// </summary>
  public static void APhotoEntersTheLibraryOnceItsOwnStepsAreDoneRightAfterAndWithoutWaitingForTheImport(CopiesImport run)
  {
    var problems = Entry(run.Samples, run.NewPhotos, run.Name, run.Stages, run.PhotosBefore);
    Require(
        problems.Count == 0,
        $"Library entry gate: a photo enters the Library only when its own steps are done (preview, merged date and place, sensitivity check, faces, tags, text, colours), right after them, never waiting for the rest of the import; {string.Join("; ", problems)}.");
  }

  /// <summary>
  /// The text reading fails for every photo of an import (its models are damaged). Each photo still enters the Library
  /// once its other steps are done, right after them, and never before.
  /// </summary>
  public static void AFailedOptionalStepDoesNotHoldAPhotoBack(TextFailsImport run)
  {
    var text = run.Final.WorkOf("read_text").ToArray();
    Require(
        run.Stages.Contains("read_text") && text.Length > 0 && text.All(item => item.State is "blocked" or "failed"),
        $"Library entry gate: the text reading step runs and fails for every photo of this import; its work ended {string.Join(", ", text.GroupBy(item => item.State).Select(group => $"{group.Count()} {group.Key}"))}.");
    var problems = Entry(run.Samples, run.Files, file => Path.GetFileName(file.Path), run.Stages, photosBefore: 0);
    var final = run.Samples[^1];
    var left = run.Files.Where(file => final.Database.PhotoOf(file) is not { } id || !final.InView.Contains(id)).Select(file => Path.GetFileName(file.Path)).ToArray();
    if (left.Length > 0)
    {
      problems.Add($"{left.Length} photos never entered: {string.Join(", ", left)}");
    }

    Require(problems.Count == 0, $"Library entry gate: a failed optional step (the text reading) never holds a photo back; it enters once its other steps are done; {string.Join("; ", problems)}.");
  }

  /// <summary>What of a photo's own steps is not done yet, or null when they all are.</summary>
  public static string? Waiting(LibrarySnapshot database, string minnexItemId, IReadOnlyList<string> stages)
  {
    var photo = database.Photos[minnexItemId];
    var missing = new List<string>();
    if (!photo.HasThumbnail)
    {
      missing.Add("preview");
    }

    if (!photo.Merged)
    {
      missing.Add("merged date and place");
    }

    if (photo.Assessed != 1)
    {
      missing.Add("sensitivity check");
    }

    foreach (var (stage, name) in OwnSteps.Where(step => stages.Contains(step.Stage)))
    {
      var work = database.WorkOf(stage).Where(item => item.MinnexItemId == minnexItemId).ToArray();
      if (work.Length == 0 || work.Any(item => !item.Ended))
      {
        missing.Add(name);
      }
    }

    return missing.Count == 0 ? null : string.Join(", ", missing);
  }

  private static List<string> Entry(IReadOnlyList<LibrarySample> samples, IReadOnlyList<PlantedFile> photos, Func<PlantedFile, string> name, IReadOnlyList<string> stages, int photosBefore)
  {
    var done = new Dictionary<string, double>(StringComparer.Ordinal);
    var entered = new Dictionary<string, double>(StringComparer.Ordinal);
    var early = new SortedDictionary<string, string>(StringComparer.Ordinal);
    (double Seconds, long Counted, int Done)? countedEarly = null;
    foreach (var sample in samples)
    {
      foreach (var photo in photos)
      {
        if (sample.Database.PhotoOf(photo) is not { } id || !sample.Database.Photos.ContainsKey(id))
        {
          continue;
        }

        // A photo is judged when it enters: steps that run again later, after a richer file of it arrived, keep it in.
        var waiting = Waiting(sample.Database, id, stages);
        if (waiting is null)
        {
          done.TryAdd(name(photo), sample.Seconds);
        }

        if (sample.InView.Contains(id) && entered.TryAdd(name(photo), sample.Seconds) && waiting is not null)
        {
          early.TryAdd(name(photo), $"at {sample.Seconds:F1} s without its {waiting}");
        }
      }

      if (sample.ItemCount > photosBefore + done.Count)
      {
        countedEarly ??= (sample.Seconds, sample.ItemCount, photosBefore + done.Count);
      }
    }

    var problems = new List<string>();
    if (early.Count > 0)
    {
      problems.Add($"{early.Count} photos were in the Library before their own steps were done ({string.Join("; ", early.Select(entry => $"{entry.Key} {entry.Value}"))})");
    }

    if (countedEarly is { } counted)
    {
      problems.Add($"the Library counted {counted.Counted} photos at {counted.Seconds:F1} s when {counted.Done} had their steps done");
    }

    var late = done.Where(entry => !entered.TryGetValue(entry.Key, out var at) || at - entry.Value > RightAfter.TotalSeconds)
        .Select(entry => entered.TryGetValue(entry.Key, out var at) ? $"{entry.Key} {at - entry.Value:F1} s after" : $"{entry.Key} never").ToArray();
    if (late.Length > 0)
    {
      problems.Add($"{late.Length} photos did not enter within {RightAfter.TotalSeconds:F0} s of their steps ({string.Join(", ", late)})");
    }

    if (entered.Count > 0 && done.Count > 1 && entered.Values.Min() >= done.Values.Max() - 1)
    {
      problems.Add($"the photos entered only when the last one was done ({entered.Values.Min():F1} s), waiting for the rest of the import");
    }

    return problems;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
