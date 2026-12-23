using System.Numerics;

namespace Minnex.Photos.Sidecar;

/// <summary>Why two file copies were compared: the rule that found them first.</summary>
public enum CopyCandidateSource
{
  /// <summary>The same capture time to the second and nearly the same dHash.</summary>
  ImportMoment,

  /// <summary>The nearest look-alike at 0.97 or more with at least twice the pixels.</summary>
  SmallerCopy,

  /// <summary>A look-alike at 0.95 or more on any day, or at 0.90 or more taken the same day or where either date is weak.</summary>
  LookAlike,

  /// <summary>A dHash within 4 bits, found through an index of dHash segments.</summary>
  DhashIndex,

  /// <summary>Two stills with the same Apple content identifier: a suggestion the face veto and the pixels decide.</summary>
  ContentIdentifier,
}

/// <summary>What decided a pair of file copies.</summary>
public enum CopyPairSignal
{
  SameBytes,
  Pixels,
  VetoedByPixels,
  VetoedByTime,
  VetoedByCounter,
  VetoedByContentId,
  VetoedByExposure,
  VetoedByFaces,

  /// <summary>The pair itself passed, but another file of one group was refused with a file of the other.</summary>
  VetoedByGroup,

  /// <summary>The user said the two files are not the same photo.</summary>
  UserSplit,
}

public enum CopyPairOutcome
{
  Joined,
  Refused,
}

/// <summary>Two file copies to compare, the lower id first, and the rule that found them.</summary>
public readonly record struct CopyCandidate(string First, string Second, CopyCandidateSource Source)
{
  public static CopyCandidate Create(string left, string right, CopyCandidateSource source) =>
          string.CompareOrdinal(left, right) <= 0 ? new(left, right, source) : new(right, left, source);
}

/// <summary>A look-alike of a file copy by image embedding: its id and cosine.</summary>
public readonly record struct CopyNeighbor(string FileCopyId, float Cosine);

/// <summary>
/// The decision for one pair: joined or refused, the signal that decided it, the same-shot score when the pair was
/// scored, and whether it was compared (scored, or refused by a media-content veto before scoring). The group guard
/// reads compared refusals.
/// </summary>
public sealed record CopyPairDecision(
        string First,
        string Second,
        CopyCandidateSource? Source,
        double? Score,
        CopyPairOutcome Outcome,
        CopyPairSignal Signal,
        bool Compared);

/// <summary>
/// The candidate pairs of file copies that might be one photo. File names are never a rule; only candidate pairs are
/// ever compared, and a candidate is never a join by itself.
/// </summary>
public static class CopyCandidates
{
  public const int ImportDhashDistance = 5;
  public const int ImportDhashDistanceWithFractions = 8;
  public const float SmallerCopyCosine = 0.97f;
  public const float LookAlikeCosine = 0.90f;

  /// <summary>A look-alike this near is a candidate on any day: the near-duplicate line the similarity sweep draws.</summary>
  public const float AnyDayLookAlikeCosine = 0.95f;
  public const int IndexDhashDistance = 4;

  /// <summary>At most this many dHash neighbours per file, nearest first, as the similar-items lists hold 12.</summary>
  public const int IndexNeighbors = 12;

  /// <summary>
  /// A dHash segment shared by more files than this, or by more than 1/32 of the files, says little (flat or plain
  /// gradient pictures hash alike) and is not searched. Real dHash segments are uneven (the fullest bucket of a
  /// public corpus of 11,800 photos held 58 to 143 times the mean), so the limit grows with the library.
  /// </summary>
  public const int IndexBucketLimit = 256;
  public const int IndexBucketShare = 32;

  /// <summary>
  /// The candidate pairs among <paramref name="files"/>: the same capture second with nearly the same dHash, a smaller
  /// copy, a look-alike, and a dHash within 4 bits, the file's own or one of its picture turned (at most the 12 nearest
  /// per file, leaving out segments shared by too many files). <paramref name="neighbors"/> holds each file copy's nearest look-alikes by image embedding,
  /// nearest first. With <paramref name="involving"/>, only pairs with at least one of
  /// those file copies are returned (an incremental sweep's new or changed files); <paramref name="files"/> must still
  /// hold every file copy they can pair with, which for the dHash index is every file copy with a dHash. Pairs whose files already share
  /// a minnex item by <paramref name="itemOf"/> are left out. A pair found by several rules keeps the first rule, in
  /// the order of <see cref="CopyCandidateSource"/>.
  /// </summary>
  /// <param name="dhashPairs">
  /// The pairs within 4 dHash bits that a library-wide index found for the involved files, by the same rule; when
  /// given, the dHash rule suggests them instead of indexing <paramref name="files"/>, so an incremental sweep need
  /// not load every file copy of the library.
  /// </param>
  public static IReadOnlyList<CopyCandidate> Find(
          IReadOnlyCollection<CopyEvidence> files,
          IReadOnlyDictionary<string, IReadOnlyList<CopyNeighbor>> neighbors,
          IReadOnlySet<string>? involving = null,
          IReadOnlyDictionary<string, string>? itemOf = null,
          IReadOnlyList<(string First, string Second)>? dhashPairs = null,
          CopyThresholds? thresholds = null)
  {
    ArgumentNullException.ThrowIfNull(files);
    ArgumentNullException.ThrowIfNull(neighbors);
    var limits = thresholds ?? CopyThresholds.Defaults;
    var byId = files.ToDictionary(file => file.FileCopyId, StringComparer.Ordinal);
    var found = new Dictionary<(string, string), CopyCandidateSource>();

    void Suggest(string left, string right, CopyCandidateSource source)
    {
      if (left == right || !byId.ContainsKey(left) || !byId.ContainsKey(right))
      {
        return;
      }

      if (involving is not null && !involving.Contains(left) && !involving.Contains(right))
      {
        return;
      }

      if (itemOf is not null && itemOf.TryGetValue(left, out var leftItem) && itemOf.TryGetValue(right, out var rightItem) && leftItem == rightItem)
      {
        return;
      }

      var candidate = CopyCandidate.Create(left, right, source);
      found.TryAdd((candidate.First, candidate.Second), source);
    }

    // 1. The same capture time as text, to the second, whatever its source, and nearly the same dHash.
    foreach (var moment in files.Where(file => file.Time is not null && file.Dhash is not null).GroupBy(file => file.Time!.Second, StringComparer.Ordinal))
    {
      var members = moment.OrderBy(file => file.FileCopyId, StringComparer.Ordinal).ToArray();
      for (var left = 0; left < members.Length; left++)
      {
        for (var right = left + 1; right < members.Length; right++)
        {
          var (a, b) = (members[left], members[right]);
          var both = a.Time!.SubsecondDigits is not null && b.Time!.SubsecondDigits is not null;
          if (both && a.Time.SubsecondDigits != b.Time!.SubsecondDigits)
          {
            continue;
          }

          var distance = BitOperations.PopCount((ulong)(a.Dhash!.Value ^ b.Dhash!.Value));
          if (distance <= (both ? limits.ImportDhashWithFractions : limits.ImportDhash))
          {
            Suggest(a.FileCopyId, b.FileCopyId, CopyCandidateSource.ImportMoment);
          }
        }
      }
    }

    // 2. A smaller copy: the first look-alike at 0.97 or more with at least twice the pixel area.
    foreach (var file in files)
    {
      if (file.PixelArea <= 0 || !neighbors.TryGetValue(file.FileCopyId, out var list))
      {
        continue;
      }

      foreach (var neighbor in list)
      {
        if (neighbor.Cosine < limits.SmallerCopyCosine)
        {
          break;
        }

        if (byId.TryGetValue(neighbor.FileCopyId, out var bigger) && bigger.PixelArea >= 2 * file.PixelArea)
        {
          Suggest(file.FileCopyId, neighbor.FileCopyId, CopyCandidateSource.SmallerCopy);
          break;
        }
      }
    }

    // 3. Look-alikes at 0.95 or more on any day; at 0.90 or more taken the same day, or where either file has no time
    // or a weak one.
    foreach (var file in files)
    {
      if (!neighbors.TryGetValue(file.FileCopyId, out var list))
      {
        continue;
      }

      foreach (var neighbor in list)
      {
        if (neighbor.Cosine < limits.LookAlikeCosine)
        {
          break;
        }

        if (!byId.TryGetValue(neighbor.FileCopyId, out var other))
        {
          continue;
        }

        var sameDayOrUnsure = file.Time is null || other.Time is null || file.Time.IsWeak || other.Time.IsWeak || file.Time.Day == other.Time.Day;
        if (sameDayOrUnsure || neighbor.Cosine >= limits.AnyDayLookAlikeCosine)
        {
          Suggest(file.FileCopyId, neighbor.FileCopyId, CopyCandidateSource.LookAlike);
        }
      }
    }

    // 4. A dHash within 4 bits, the file's own or one of its picture turned, against the others' own dHashes.
    if (dhashPairs is not null)
    {
      foreach (var (first, second) in dhashPairs)
      {
        Suggest(first, second, CopyCandidateSource.DhashIndex);
      }

      return Sorted(found);
    }

    var withHash = files.Where(file => file.Dhash is not null).OrderBy(file => file.FileCopyId, StringComparer.Ordinal).ToArray();
    var maxDistance = limits.PerceptualHamming;
    var segmentCount = maxDistance <= IndexDhashDistance ? 5 : maxDistance + 1;
    var bucketLimit = maxDistance <= IndexDhashDistance ? Math.Max(IndexBucketLimit, withHash.Length / IndexBucketShare) : int.MaxValue;
    var index = new DhashIndex(withHash.Select(file => file.Dhash!.Value).ToArray(), bucketLimit, segmentCount);
    var near = new List<(int Position, int Distance)>[withHash.Length];
    Parallel.For(
            0,
            withHash.Length,
            () => (Seen: new int[withHash.Length], Slot: new int[withHash.Length], Stamp: 0),
            (position, _, scratch) =>
            {
              var file = withHash[position];
              if (involving is null || involving.Contains(file.FileCopyId))
              {
                var queries = (file.TurnedDhashes ?? Array.Empty<long>()).Prepend(file.Dhash!.Value).ToArray();
                near[position] = index.Near(queries, position, maxDistance, IndexNeighbors, scratch.Seen, ++scratch.Stamp, scratch.Slot);
              }

              return scratch;
            },
            _ => { });
    for (var position = 0; position < withHash.Length; position++)
    {
      foreach (var (other, _) in near[position] ?? new List<(int, int)>())
      {
        Suggest(withHash[position].FileCopyId, withHash[other].FileCopyId, CopyCandidateSource.DhashIndex);
      }
    }

    return Sorted(found);
  }

  private static CopyCandidate[] Sorted(Dictionary<(string, string), CopyCandidateSource> found) =>
          found
                  .Select(pair => new CopyCandidate(pair.Key.Item1, pair.Key.Item2, pair.Value))
                  .OrderBy(candidate => candidate.First, StringComparer.Ordinal)
                  .ThenBy(candidate => candidate.Second, StringComparer.Ordinal)
                  .ToArray();
}

/// <summary>
/// Media-content checks that prove two file copies are different shots before the pixel test.
/// Metadata disagreements (timestamps, counters, content identifiers, or exposure) never veto a join.
/// </summary>
public static class CopyVetoes
{
  public const double FaceFramingTolerance = 0.03;
  public const double FaceMatchDistance = 0.08;
  public const double FaceDifference = 30;

  /// <summary>The media-content veto that refuses the pair, or null when none does.</summary>
  public static CopyPairSignal? Check(CopyEvidence first, CopyEvidence second)
  {
    ArgumentNullException.ThrowIfNull(first);
    ArgumentNullException.ThrowIfNull(second);
    return FacesDiffer(first.Faces, second.Faces) ? CopyPairSignal.VetoedByFaces : null;
  }

  public static bool ContentIdentifiersDiffer(CopyCounters first, CopyCounters second) =>
          first.ContentIdentifier is not null && second.ContentIdentifier is not null
          && !string.Equals(first.ContentIdentifier, second.ContentIdentifier, StringComparison.Ordinal);

  /// <summary>
  /// For the same camera model, or when neither file names one: the image number, file number or shutter count is
  /// on both and differs. Files of different models, or where only one names a model, are not compared.
  /// </summary>
  public static bool CountersDiffer(CopyCounters first, CopyCounters second)
  {
    if (!string.Equals(first.CameraModel ?? string.Empty, second.CameraModel ?? string.Empty, StringComparison.Ordinal))
    {
      return false;
    }

    return Differs(first.ImageNumber, second.ImageNumber)
            || Differs(first.FileNumber, second.FileNumber)
            || Differs(first.ShutterCount, second.ShutterCount);

    static bool Differs(string? left, string? right) =>
            left is not null && right is not null && !string.Equals(left, right, StringComparison.Ordinal);
  }

  /// <summary>Any of aperture, shutter time and ISO recorded by both and different; a missing value says nothing.</summary>
  public static bool ExposureDiffers(ExposureValues first, ExposureValues second) =>
          (first.FNumber is { } fa && second.FNumber is { } fb && !NearlyEqual(fa, fb))
          || (first.ShutterTime is not null && second.ShutterTime is not null && !string.Equals(first.ShutterTime, second.ShutterTime, StringComparison.Ordinal))
          || (first.Iso is { } ia && second.Iso is { } ib && !NearlyEqual(ia, ib));

  /// <summary>
  /// Where both files frame the picture the same way (aspect ratios within 3% of the first's) and have read faces:
  /// a face whose nearest face in the other file lies within 0.08 of the frame differs when the largest of the smile
  /// difference, the sideways-gaze difference and three times the head-turn difference is over 30.
  /// </summary>
  public static bool FacesDiffer(FaceWitness? first, FaceWitness? second)
  {
    if (first is null || second is null || first.Faces.Count == 0 || second.Faces.Count == 0 || first.AspectRatio <= 0 || second.AspectRatio <= 0)
    {
      return false;
    }

    if (Math.Abs(first.AspectRatio - second.AspectRatio) > FaceFramingTolerance * first.AspectRatio)
    {
      return false;
    }

    foreach (var face in first.Faces)
    {
      WitnessFace? nearest = null;
      var nearestDistance = double.PositiveInfinity;
      foreach (var other in second.Faces)
      {
        var distance = Math.Sqrt(Math.Pow(other.CentreX - face.CentreX, 2) + Math.Pow(other.CentreY - face.CentreY, 2));
        if (distance < FaceMatchDistance && distance < nearestDistance)
        {
          nearest = other;
          nearestDistance = distance;
        }
      }

      if (nearest is not { } match)
      {
        continue;
      }

      var (x, y) = (face.Expression, match.Expression);
      var difference = Math.Max(Math.Max(Math.Abs(x.Smile - y.Smile), Math.Abs(x.Sideways - y.Sideways)), 3 * Math.Abs(x.Turn - y.Turn));
      if (difference > FaceDifference)
      {
        return true;
      }
    }

    return false;
  }

  private static bool NearlyEqual(double left, double right) =>
          Math.Abs(left - right) <= 1e-9 * Math.Max(1, Math.Max(Math.Abs(left), Math.Abs(right)));
}
