using System.Text.Json.Nodes;

/// <summary>
/// Copies first: a file of a photo already in the library or in the import joins that photo as a file
/// copy with its own path and evidence, so the library grows by distinct photos, not files, and a copy never enters as
/// a new photo. The pixel and AI steps run once per photo, on the file it shows; its copies never run them, except the
/// picture a near-duplicate's copy decision needs. What each planted file is, not what the engine decided, says which
/// files may be read.
/// </summary>
internal static class CopiesFirstTests
{
  /// <summary>The pixel and AI steps: previews, embeddings, the sensitivity detector, readings and tags, sensitivity, faces, animals, text, colours, score.</summary>
  private static readonly string[] PixelSteps =
  {
    "generate_thumbnails", "embed_image", "detect_sensitivity", "read_image", "assess_sensitivity",
    "detect_faces", "read_faces", "detect_pets", "read_text", "analyze_color", "score_items",
  };

  /// <summary>
  /// While the import runs, the Library never counts more photos than the distinct photos it has, and never shows one
  /// photo twice, as itself and as a copy. Once the engine is done, every planted copy (the same bytes in other
  /// folders, of new photos and of photos already in the library, and the photo made smaller, saved again or turned a
  /// quarter) is a file copy of its photo, with its own path; each photo shows its richest file, and no two photos
  /// ended as one.
  /// </summary>
  public static void TheLibraryGrowsByPhotosNotFilesAndEveryCopyIsAFileCopyOfItsPhoto(CopiesImport run)
  {
    var problems = new List<string>();
    var most = run.Samples.MaxBy(sample => sample.ItemCount)!;
    if (most.ItemCount > run.PhotosAfter)
    {
      problems.Add($"the Library counted {most.ItemCount} photos at {most.Seconds:F1} s while the library had {run.PhotosAfter} distinct photos");
    }

    var shownTwice = new SortedDictionary<string, double>(StringComparer.Ordinal);
    foreach (var sample in run.Samples)
    {
      foreach (var photo in run.PhotosOfImport)
      {
        var shown = run.FilesOf(photo).Select(sample.Database.PhotoOf).OfType<string>().Distinct(StringComparer.Ordinal).Count(sample.InView.Contains);
        if (shown > 1)
        {
          shownTwice.TryAdd(run.Name(run.PhotoFile(photo)), sample.Seconds);
        }
      }
    }

    if (shownTwice.Count > 0)
    {
      problems.Add($"{shownTwice.Count} photos were shown twice, as the photo and as a copy of it ({string.Join(", ", shownTwice.Select(entry => $"{entry.Key} from {entry.Value:F1} s"))})");
    }

    var final = run.Final;
    if (final.Photos.Count != run.PhotosAfter)
    {
      problems.Add($"once done the library holds {final.Photos.Count} photos for {run.PhotosAfter} distinct photos");
    }

    var notJoined = new List<string>();
    foreach (var copy in run.Copies)
    {
      var held = final.PhotoOf(copy);
      if (held is null)
      {
        notJoined.Add($"{run.Name(copy)} is not in the library as a file of its own");
      }
      else if (held != final.PhotoOf(run.PhotoFile(copy.Photo)))
      {
        notJoined.Add($"{run.Name(copy)} ({copy.Kind}) is a photo of its own, not a file copy of {run.Name(run.PhotoFile(copy.Photo))}");
      }
    }

    if (notJoined.Count > 0)
    {
      problems.Add($"{notJoined.Count} copies did not join their photo: {string.Join("; ", notJoined)}");
    }

    // A photo shows its richest file: never its smaller or saved-again copy.
    foreach (var poorer in run.Copies.Where(copy => copy.Kind is PlantedKind.Resized or PlantedKind.Resaved))
    {
      if (final.PhotoOf(poorer) is { } id && final.Photos.TryGetValue(id, out var photo) && final.FileOfPath.TryGetValue(EngineImportLibrary.PathKey(poorer.Path), out var file) && photo.ShownFileCopyId == file)
      {
        problems.Add($"{run.Name(run.PhotoFile(poorer.Photo))} shows its {(poorer.Kind == PlantedKind.Resized ? "smaller" : "saved-again")} copy {run.Name(poorer)}, not its richer file");
      }
    }

    foreach (var joined in run.Library.Concat(run.Import).GroupBy(final.PhotoOf).Where(group => group.Key is not null && group.Select(file => file.Photo).Distinct(StringComparer.Ordinal).Count() > 1))
    {
      problems.Add($"different photos ended as one: {string.Join(", ", joined.Select(run.Name))}");
    }

    Require(problems.Count == 0, $"Copies first: the library grows by distinct photos, not files, and each duplicate is a file copy of its photo with its own path; {string.Join("; ", problems)}.");
  }

  /// <summary>
  /// Once the engine is done, each pixel and AI step of the import worked once for each new photo on the file the
  /// photo shows, and never for a photo the library already had, by what each planted file is. A copy never ran them,
  /// with two exceptions: a near-duplicate's preview, which its copy decision needs, and the steps that ran on a copy of a
  /// new photo decided its photo before a richer file arrived and became the one shown. So a new photo is decided a photo
  /// of its own at most once and its original shown at most once after that; a copy of a new photo is shown only when it
  /// arrived richer than every file of it decided before its check started (saved again or turned at full size, after a
  /// smaller copy) while its original had no preview for that check to read; an original that comes after its copy turned
  /// a quarter and saved again was decided its photo may join that copy, no richer than it, with only the preview its
  /// decision read; a copy of a photo the library had is never decided a photo of its own nor shown in place of its richer
  /// file; and each step works on a photo at most once per such decision. A step that leaves a copy to its photo makes no
  /// work item for it, or one that says it skipped it.
  /// </summary>
  public static void PixelAndAiStepsRunOncePerPhotoOnTheFileItShows(CopiesImport run)
  {
    var final = run.Final;
    string? FileOf(PlantedFile file) => final.FileOfPath.TryGetValue(EngineImportLibrary.PathKey(file.Path), out var id) ? id : null;
    // What each file's near-duplicate decision was, when the check that made it started reading, and when the engine
    // wrote it.
    var decisions = final.WorkOf("join_near_duplicates")
        .Where(done => done.State is "completed" or "failed" && !done.Skipped && done.FileCopyId is not null)
        .Select(done => (File: done.FileCopyId!, Value: done.State == "failed" ? "failed" : JsonNode.Parse(done.Output ?? "{}")?["near_duplicate_decision"]?.GetValue<string>(), Started: done.StartedAt ?? done.CompletedAt ?? string.Empty, At: done.CompletedAt ?? string.Empty))
        .Where(decision => decision.Value is not null)
        .ToDictionary(decision => decision.File, StringComparer.Ordinal);

    // When each file's previews were made, by the engine's clock.
    var previewed = final.WorkOf("generate_thumbnails")
        .Where(done => done.State == "completed" && !done.Skipped && done.FileCopyId is not null && done.CompletedAt is not null)
        .ToDictionary(done => done.FileCopyId!, done => done.CompletedAt!, StringComparer.Ordinal);

    // A copy at the full size of its photo arrived richer than every file of it decided before its check started, all
    // made smaller, while the original had no preview for that check to find.
    bool ArrivedRicher(PlantedFile copy, string started)
    {
      var others = run.Import.Where(file => file.Photo == copy.Photo && file != copy).Select(file => (Planted: file, Id: FileOf(file))).ToArray();
      return copy.Kind is PlantedKind.Resaved or PlantedKind.Turned
          && others.Where(file => file.Id is not null && decisions.TryGetValue(file.Id, out var before) && string.CompareOrdinal(before.At, started) < 0).All(file => file.Planted.Kind == PlantedKind.Resized)
          && others.Where(file => !file.Planted.IsCopy).All(file => file.Id is null || !previewed.TryGetValue(file.Id, out var made) || string.CompareOrdinal(made, started) > 0);
    }

    // An original whose decision came after its copy, turned a quarter and saved again at a quality that gave it as many
    // bytes or more, was decided its photo: that copy is not more compressed, so it stays shown and the original joins it.
    bool CameAfterItsTurnedCopy(PlantedFile original, string? value, string at) =>
        !original.IsCopy && value == "copy"
        && run.Import.Any(file => file.Photo == original.Photo && file.Kind == PlantedKind.Turned && FileOf(file) is { } id
            && decisions.TryGetValue(id, out var before) && before.Value is "photo" or "shown" && string.CompareOrdinal(before.At, at) < 0
            && file.Size >= original.Size);

    var problems = new List<string>();
    // The files of each photo the picture steps may read: a new photo's files decided a photo of its own or shown, else
    // the file it shows; a copy of a photo the library had, never, as none of the planted copies is richer than it.
    var readable = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
    // The originals whose copy decision read their preview, as a near-duplicate's does.
    var previewOnly = new HashSet<string>(StringComparer.Ordinal);
    foreach (var photo in run.PhotosOfImport)
    {
      var files = run.Import.Where(file => file.Photo == photo).Select(file => (Planted: file, Id: FileOf(file))).Where(file => file.Id is not null).ToArray();
      var decided = files.Where(file => decisions.ContainsKey(file.Id!)).Select(file => (file.Planted, Decision: decisions[file.Id!])).ToArray();
      // A check that failed leaves its file a photo of its own.
      var ownPhoto = decided.Where(file => file.Decision.Value is "photo" or "failed").ToArray();
      var shown = decided.Where(file => file.Decision.Value == "shown").ToArray();
      var name = run.Name(run.PhotoFile(photo));
      if (!run.IsNew(photo))
      {
        foreach (var (planted, decision) in ownPhoto.Concat(shown))
        {
          problems.Add($"{run.Name(planted)}, a {planted.Kind.ToString().ToLowerInvariant()} copy of {name} the library had, was decided {decision.Value}");
        }

        readable[photo] = new HashSet<string>(StringComparer.Ordinal);
        continue;
      }

      if (ownPhoto.Length > 1)
      {
        problems.Add($"{name} was decided a photo of its own {ownPhoto.Length} times ({string.Join(", ", ownPhoto.Select(file => run.Name(file.Planted)))})");
      }

      foreach (var (planted, decision) in shown)
      {
        if (planted.IsCopy && !ArrivedRicher(planted, decision.Started))
        {
          problems.Add($"{run.Name(planted)}, a {planted.Kind.ToString().ToLowerInvariant()} copy of {name}, was shown in place of its richer original");
        }
        else if (!ownPhoto.Any(other => string.CompareOrdinal(other.Decision.At, decision.At) < 0))
        {
          problems.Add($"{run.Name(planted)} was shown though no copy of it was decided its photo before");
        }
      }

      previewOnly.UnionWith(decided.Where(file => CameAfterItsTurnedCopy(file.Planted, file.Decision.Value, file.Decision.At)).Select(file => FileOf(file.Planted)!));
      var item = final.PhotoOf(run.PhotoFile(photo));
      var shownFile = item is not null && final.Photos.TryGetValue(item, out var held) ? held.ShownFileCopyId : null;
      readable[photo] = decided.Length > 0
          ? ownPhoto.Concat(shown).Select(file => FileOf(file.Planted)!).ToHashSet(StringComparer.Ordinal)
          : new HashSet<string>(shownFile is null ? Array.Empty<string>() : new[] { shownFile }, StringComparer.Ordinal);
    }

    foreach (var step in PixelSteps.Where(run.Stages.Contains))
    {
      var missed = new List<string>();
      var others = new List<string>();
      var more = new List<string>();
      foreach (var photo in run.PhotosOfImport)
      {
        var name = run.Name(run.PhotoFile(photo));
        var item = final.PhotoOf(run.PhotoFile(photo));
        var shown = item is not null && final.Photos.TryGetValue(item, out var held) ? held.ShownFileCopyId : null;
        var files = run.Import.Where(file => file.Photo == photo).ToDictionary(file => FileOf(file) ?? file.Path, file => file, StringComparer.Ordinal);
        var work = final.WorkOf(step).Where(done => done.DidWork && done.FileCopyId is { } copy && files.ContainsKey(copy)).ToArray();
        var onShown = work.Count(done => done.FileCopyId == shown);
        if (run.IsNew(photo) && onShown != 1)
        {
          missed.Add($"{name} {onShown}x");
        }

        foreach (var file in work.GroupBy(done => done.FileCopyId!, StringComparer.Ordinal))
        {
          var planted = files[file.Key];
          // A near-duplicate's preview is what its copy decision reads.
          var preview = step == "generate_thumbnails" && (planted.Kind is PlantedKind.Resized or PlantedKind.Resaved or PlantedKind.Turned || previewOnly.Contains(file.Key));
          if (!preview && !readable[photo].Contains(file.Key))
          {
            others.Add(run.Name(planted));
          }
          else if (file.Count() > 1)
          {
            more.Add($"{run.Name(planted)} {file.Count()}x");
          }
        }
      }

      if (others.Count > 0)
      {
        problems.Add($"{step} ran on {others.Count} files that are no photo of their own and not the richer file their photo shows ({string.Join(", ", others)})");
      }

      if (more.Count > 0)
      {
        problems.Add($"{step} worked on {more.Count} files more than once ({string.Join(", ", more)})");
      }

      if (missed.Count > 0)
      {
        problems.Add($"{step} did not run once on the file {missed.Count} new photos show ({string.Join(", ", missed)})");
      }
    }

    Require(problems.Count == 0, $"Pixel work once per photo: the pixel and AI steps run once per photo on the file it shows, never for its copies (each new photo once, a photo the library had not again); {string.Join("; ", problems)}.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
