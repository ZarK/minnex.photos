using System.Globalization;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The file copies of one capture that their recorded capture data pairs:
/// a Live Photo's still and clip share Apple's content identifier; a RAW and its processed still
/// pair on a shared content identifier, or on capture evidence (camera model and capture moment)
/// or matching filename stem within 1 second from the same camera, verified by visual similarity
/// against the RAW file's embedded preview.
/// </summary>
internal static class CapturePairs
{
  /// <summary>Fractions this close are one moment; frames of a burst are further apart.</summary>
  private const double FractionTolerance = 0.005;

  /// <summary>Maximum time difference in seconds for same-stem RAW+JPEG pairing.</summary>
  private const double StemTimeToleranceSeconds = 1.0;

  /// <summary>The roles of the RAW pairs among the files: file copy id -> "processed_still" or "raw_source".</summary>
  public static IReadOnlyDictionary<string, string> RawRoles(
      IReadOnlyCollection<SweepFile> files,
      Func<string, string, double?>? scorePair = null,
      double sameShotThreshold = SameShotScore.Threshold)
  {
    ArgumentNullException.ThrowIfNull(files);
    var comparable = files.Where(file => file.Comparable).ToArray();
    var roles = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var pair in Find(comparable, comparable.Select(file => file.FileCopyId).ToHashSet(StringComparer.Ordinal), scorePair, sameShotThreshold).Where(pair => pair.Kind == CapturePairKind.Raw))
    {
      roles.TryAdd(pair.Still, "processed_still");
      roles.TryAdd(pair.Partner, "raw_source");
    }

    return roles;
  }

  public static IReadOnlyList<CapturePair> Find(
      IReadOnlyList<SweepFile> files,
      IReadOnlySet<string> involving,
      Func<string, string, double?>? scorePair = null,
      double sameShotThreshold = SameShotScore.Threshold)
  {
    ArgumentNullException.ThrowIfNull(files);
    ArgumentNullException.ThrowIfNull(involving);
    var pairs = new List<CapturePair>();
    var rawPairs = new HashSet<(string Still, string Raw)>();
    var withFacts = files.Where(file => file.Facts is not null).ToArray();

    SameShotPictureCache? localCache = null;
    Dictionary<string, SweepFile>? byId = null;
    bool VisuallyMatches(string stillId, string rawId)
    {
      double? score;
      if (scorePair is not null)
      {
        score = scorePair(stillId, rawId);
      }
      else
      {
        if (localCache is null)
        {
          byId = new Dictionary<string, SweepFile>(StringComparer.Ordinal);
          foreach (var file in files)
          {
            byId[file.FileCopyId] = file;
          }

          localCache = new SameShotPictureCache(
              id => byId.TryGetValue(id, out var file) && file.LargeTierPath is { } path ? SameShotPicture.TryLoad(path) : null,
              CopySweep.PictureCacheCapacity);
        }

        score = localCache.Score(stillId, rawId);
      }

      return score is { } value && value >= sameShotThreshold;
    }

    void AddRawPair(string stillId, string rawId)
    {
      if (rawPairs.Add((stillId, rawId)))
      {
        pairs.Add(new CapturePair(stillId, rawId, CapturePairKind.Raw));
      }
    }

    // 1. Shared content identifier: Live Photos (still + clip) and RAW+JPEG pairs carrying the same content id.
    foreach (var group in withFacts.Where(file => file.Facts!.ContentId is not null).GroupBy(file => file.Facts!.ContentId!, StringComparer.Ordinal))
    {
      var stills = group.Where(file => !file.Facts!.IsVideo).ToArray();
      foreach (var clip in group.Where(file => file.Facts!.IsVideo))
      {
        foreach (var still in stills)
        {
          if (involving.Contains(still.FileCopyId) || involving.Contains(clip.FileCopyId))
          {
            pairs.Add(new CapturePair(still.FileCopyId, clip.FileCopyId, CapturePairKind.LivePhoto));
          }
        }
      }

      var photos = group.Where(file => file.Facts!.MediaKind == CopyFileFacts.Photo).ToArray();
      foreach (var raw in group.Where(file => file.Facts!.IsRaw))
      {
        foreach (var still in photos)
        {
          if (involving.Contains(still.FileCopyId) || involving.Contains(raw.FileCopyId))
          {
            AddRawPair(still.FileCopyId, raw.FileCopyId);
          }
        }
      }
    }

    // 2. Capture evidence (same camera model, moment, and capture settings), verified by visual similarity.
    foreach (var group in withFacts.Where(file => file.Facts!.Moment is not null && file.Facts.CounterModel is not null).GroupBy(file => (file.Facts!.Moment!.Second, file.Facts.CounterModel!)))
    {
      var stills = group.Where(file => file.Facts!.MediaKind == CopyFileFacts.Photo).ToArray();
      foreach (var raw in group.Where(file => file.Facts!.IsRaw))
      {
        foreach (var still in stills)
        {
          if ((involving.Contains(still.FileCopyId) || involving.Contains(raw.FileCopyId))
              && !rawPairs.Contains((still.FileCopyId, raw.FileCopyId))
              && SameCapture(raw.Facts!, still.Facts!)
              && VisuallyMatches(still.FileCopyId, raw.FileCopyId))
          {
            AddRawPair(still.FileCopyId, raw.FileCopyId);
          }
        }
      }
    }

    // 3. Matching filename stem within 1 second from the same camera (if both have one), verified by visual similarity.
    var byStem = withFacts
        .Where(file => file.Facts!.IsRaw || file.Facts.MediaKind == CopyFileFacts.Photo)
        .Select(file => (File: file, Stem: FileStem(file.RelativePath)))
        .Where(entry => entry.Stem is not null)
        .GroupBy(entry => entry.Stem!, StringComparer.OrdinalIgnoreCase);
    foreach (var group in byStem)
    {
      var stills = group.Where(entry => entry.File.Facts!.MediaKind == CopyFileFacts.Photo).Select(entry => entry.File).ToArray();
      if (stills.Length == 0)
      {
        continue;
      }

      foreach (var raw in group.Where(entry => entry.File.Facts!.IsRaw).Select(entry => entry.File))
      {
        foreach (var still in stills)
        {
          if ((involving.Contains(still.FileCopyId) || involving.Contains(raw.FileCopyId))
              && !rawPairs.Contains((still.FileCopyId, raw.FileCopyId))
              && SameStemCandidate(raw.Facts!, still.Facts!)
              && VisuallyMatches(still.FileCopyId, raw.FileCopyId))
          {
            AddRawPair(still.FileCopyId, raw.FileCopyId);
          }
        }
      }
    }

    return pairs;
  }

  private static bool SameCapture(CopyFileFacts raw, CopyFileFacts still)
  {
    var (a, b) = (raw.Moment!, still.Moment!);
    var fractionsAgree = a.Fraction is null || b.Fraction is null
        || Math.Abs(StandInTimes.FractionSeconds(a.Fraction) - StandInTimes.FractionSeconds(b.Fraction)) < FractionTolerance;
    var counters = CountersOf(raw);
    var others = CountersOf(still);
    var exposure = raw.Exposure is { } x ? new ExposureValues(x.FNumber, CopyFileFactsStore.ShutterText(x.ExposureSeconds), x.Iso) : ExposureValues.None;
    var otherExposure = still.Exposure is { } y ? new ExposureValues(y.FNumber, CopyFileFactsStore.ShutterText(y.ExposureSeconds), y.Iso) : ExposureValues.None;
    return fractionsAgree
        && !CopyVetoes.CountersDiffer(counters, others)
        && !CopyVetoes.ContentIdentifiersDiffer(counters, others)
        && !CopyVetoes.ExposureDiffers(exposure, otherExposure);
  }

  private static bool SameStemCandidate(CopyFileFacts raw, CopyFileFacts still)
  {
    if (CopyVetoes.ContentIdentifiersDiffer(CountersOf(raw), CountersOf(still)))
    {
      return false;
    }

    if (raw.CounterModel is not null && still.CounterModel is not null
        && !string.Equals(raw.CounterModel, still.CounterModel, StringComparison.Ordinal))
    {
      return false;
    }

    return TryCaptureTime(raw, out var rawTime)
        && TryCaptureTime(still, out var stillTime)
        && Math.Abs((rawTime - stillTime).TotalSeconds) <= StemTimeToleranceSeconds;
  }

  private static CopyCounters CountersOf(CopyFileFacts facts) =>
      new(facts.CounterModel, facts.Counters.ImageNumber, facts.Counters.FileNumber, facts.Counters.ShutterCount, facts.ContentId);

  private static bool TryCaptureTime(CopyFileFacts facts, out DateTime time)
  {
    var second = facts.Moment?.Second ?? (facts.Time.Precision == CapturePrecision.Datetime && !facts.Time.StandIn ? facts.CaptureSecond : null);
    if (second is null)
    {
      time = default;
      return false;
    }

    return DateTime.TryParseExact(second, "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
  }

  private static string? FileStem(string? relativePath)
  {
    if (string.IsNullOrWhiteSpace(relativePath))
    {
      return null;
    }

    var slash = relativePath.LastIndexOfAny(new[] { '/', '\\' });
    var fileName = slash >= 0 ? relativePath[(slash + 1)..] : relativePath;
    if (fileName.Length == 0)
    {
      return null;
    }

    var dot = fileName.LastIndexOf('.');
    var stem = dot > 0 ? fileName[..dot] : fileName;
    return stem.Length == 0 || stem.StartsWith('.') ? null : stem;
  }
}
