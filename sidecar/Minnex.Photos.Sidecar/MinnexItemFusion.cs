using System.Globalization;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

/// <summary>The values resolve chose for one file copy's active revision, as fusion reads them.</summary>
internal sealed record ResolvedCopyValues(
    string? CapturedAt,
    string? CapturedAtPrecision,
    string? CapturedAtTimezone,
    double? Latitude,
    double? Longitude,
    double? Altitude,
    string? CameraMake,
    string? CameraModel,
    string? LensModel,
    int? Width,
    int? Height,
    double? AspectRatio,
    double? DurationSeconds,
    int? Orientation,
    string? MimeType,
    string? Title,
    string? Description,
    string? Keywords,
    double? Aperture,
    double? ExposureTime,
    int? Iso,
    double? FocalLength,
    int? FlashFired,
    string DisplayName);

/// <summary>One file copy of a minnex item with everything fusion reads of it.</summary>
internal sealed record FusionCopy
{
  public required string FileCopyId { get; init; }

  /// <summary>The active revision; null while the file copy has none.</summary>
  public string? RevisionId { get; init; }

  /// <summary><c>present</c>, <c>missing</c> or <c>replaced</c>.</summary>
  public required string State { get; init; }

  /// <summary>The newest revision failed its checks.</summary>
  public bool Damaged { get; init; }

  /// <summary>The stored capture role: null, <c>still</c>, <c>motion_clip</c>, <c>raw_source</c> or <c>processed_still</c>.</summary>
  public string? CaptureRole { get; init; }

  /// <summary>The order the file copy was first seen in: earlier found copies win ties.</summary>
  public long FoundOrder { get; init; }

  /// <summary>The file's size in bytes.</summary>
  public long Size { get; init; }

  public required string RelativePath { get; init; }

  /// <summary>The host-independent evidence path (parent folders, source folder root, and relative path).</summary>
  public string EvidencePath { get; init; } = string.Empty;

  public required string FileFormat { get; init; }

  /// <summary>The complete content hash of the active revision, as hex.</summary>
  public string? ContentHash { get; init; }

  /// <summary>The minnex item's canonical copy now.</summary>
  public bool Canonical { get; init; }

  /// <summary>
  /// The long edge of the active revision's large preview; 0 while it has none. A preview is never larger than its
  /// picture, so one below the large tier's limit is the long edge of the picture the file holds.
  /// </summary>
  public int PreviewLongEdge { get; init; }

  /// <summary>The decode path of the active revision's large preview, or null when none exists.</summary>
  public string? LargeDecodePath { get; init; }

  /// <summary>Technical media evidence mapped from the copy's evidence document and large preview decode path.</summary>
  public VisualCopyEvidence? Evidence { get; init; }

  /// <summary>The stored visual quality score on <c>file_copies</c>, or null when unscored.</summary>
  public double? StoredScore { get; init; }

  /// <summary>The stored JSON score breakdown on <c>file_copies</c>, or null when unscored.</summary>
  public string? StoredBreakdown { get; init; }

  public CopyFileFacts? Facts { get; init; }

  public ResolvedCopyValues? Values { get; init; }

  public bool SetAside { get; init; }

  public bool Present => State == "present" && !Damaged;
}

/// <summary>The capture time the user gave a minnex item (<c>item_capture_time_intent</c>).</summary>
/// <param name="Kind"><c>datetime</c>, <c>date</c>, <c>rough</c> or <c>date_kept</c>.</param>
/// <param name="FromSort">
/// A rough date a rough sort gave in bulk (the row has the photo's place in the sort's order): it yields to a time of the
/// photo's own (<see cref="OwnEvidence.BeatsBulkDate"/>); a date the user typed for the photo yields to nothing.
/// </param>
internal sealed record UserCaptureTime(
    string Kind,
    string? LocalDateTime,
    string? Date,
    RoughDate? Rough,
    string How,
    string? SourceMinnexItemId,
    string? SourceFileCopyId,
    string? AgePersonId,
    int? AgeMonths,
    bool FromSort = false);

/// <summary>The place the user gave a minnex item (<c>item_place_intent</c>).</summary>
/// <param name="RadiusM">The size of an area (a rough place), in meters; null for a spot. An area is never a position.</param>
internal sealed record UserPlace(double Latitude, double Longitude, string? PlaceId, string? UserPlaceId, string How, string? SourceFileCopyId, double? RadiusM = null);

/// <summary>What the user decided about a minnex item that fusion applies.</summary>
/// <param name="CanonicalChoice">The file copy the user chose to show it.</param>
/// <param name="TimeRejected">"Not this time": the item takes no time from a look-alike.</param>
internal sealed record FusionIntent(string? CanonicalChoice, UserCaptureTime? Time, bool TimeRejected, UserPlace? Place, bool Scan = false, bool ScanRejected = false)
{
  public static readonly FusionIntent None = new(null, null, false, null, false, false);
}

/// <summary>A near-identical look-alike of a minnex item and its camera time, when it has one.</summary>
/// <param name="CameraMoment">Its merged camera time: a moment its camera recorded in a camera file, never lent or set by the user.</param>
internal sealed record FusionLookAlike(string MinnexItemId, float Cosine, string? CameraMoment, int? CameraMomentOffset);

/// <summary>The effective capture time of a minnex item, with its precision, source and the evidence it came from.</summary>
internal sealed record FusedCaptureTime(
    string? Local,
    int? OffsetMinutes,
    string Precision,
    string Source,
    string? From,
    long? SortKey,
    RoughDate? Rough,
    string? RoughAgePersonId,
    int? RoughAgeMonths,
    string? FolderMonthDisagrees,
    string? Subsecond,
    bool KeepDateOnly)
{
  /// <summary>The calendar day, for a moment or a day; null for a rough date or no date.</summary>
  public string? Day => Precision is CapturePrecision.Datetime or CapturePrecision.Date && Local is { Length: >= 10 } local ? local[..10] : null;
}

/// <summary>The effective location of a minnex item: the user's place, else its own GPS.</summary>
internal sealed record FusedLocation(double Latitude, double Longitude, string Source, string? From, bool StandIn);

/// <summary>What fusion decided for one minnex item.</summary>
/// <param name="FileName">The file name chosen from the names of all file copies (<see cref="MinnexItemFileName"/>).</param>
/// <param name="Folder">The folder chosen from the folders of all file copies (<see cref="MinnexItemFolder"/>).</param>
/// <param name="PixelsFileCopyId">The file copy the pixel size and orientation come from: the one the show score picks.</param>
/// <param name="DurationFileCopyId">The file copy the duration comes from: the one the show score picks of those with one.</param>
/// <param name="SettingsFileCopyId">The file copy the five camera settings come from, as one set: the one with the most of them.</param>
internal sealed record FusedItem(
    string MinnexItemId,
    CanonicalCopyChoice Canonical,
    IReadOnlyDictionary<string, FileCopyRole?> Roles,
    MergedCaptureTime? MergedTime,
    string? MergedTimeRule,
    CopyMergedValue<CopyPosition>? Position,
    CopyMergedValue<CopyMergedCamera>? Camera,
    FusedCaptureTime Time,
    FusedLocation? Location,
    string? CameraMoment,
    int? CameraMomentOffset,
    string? LentByLookAlike,
    float? LentCosine,
    string? DeviceLabel,
    bool IsVideo,
    bool IsScan,
    string PreservationFileCopyId,
    int ShownFileCount,
    bool ByteIdenticalCopies,
    int SetAsideCount,
    int FormatCount,
    ResolvedFileName FileName,
    ResolvedFolder Folder,
    string? PixelsFileCopyId,
    string? DurationFileCopyId,
    string? SettingsFileCopyId,
    string? TimeZone = null,
    IReadOnlyDictionary<string, VisualCopyScoring>? Scores = null);

/// <summary>
/// The values one minnex item takes from its file copies and its user intent. The file copy that
/// shows it is the user's choice, else the scored copy with the highest weighted quality score
/// among the copies not set aside (or all scored copies when every one is set aside), breaking ties
/// by earliest first-seen order then lowest file copy id; the RAW of a RAW+JPEG pair and a Live Photo
/// clip are not scored and never chosen automatically. Each merged value comes from the copy that has
/// it best, by a rule of its own, with the copy it came from: the file that shows the item has no
/// say. The effective capture time is the user's, else the camera time of a near-identical look-alike
/// for a stand-in time or a file date, else the merged time; the effective location is the user's
/// place, else the merged GPS.
/// </summary>
internal static class MinnexItemFusion
{
  private static readonly IReadOnlyDictionary<string, VisualCopyScoring> EmptyScores =
      new Dictionary<string, VisualCopyScoring>(StringComparer.Ordinal);
  /// <summary>A stand-in time takes the camera time of a look-alike at this cosine or more, taken the same day.</summary>
  public const float SameDayLendingCosine = 0.95f;

  /// <summary>A time from the file's own date takes the camera time of a look-alike at this cosine or more, on any day.</summary>
  public const float AnyDayLendingCosine = 0.97f;

  /// <param name="zoneAt">
  /// The time zone at a position (latitude, longitude), or null while the zones are not known: a moment then keeps
  /// its clock as written. With it, the effective time is read in the zone of the effective location
  /// (<see cref="CaptureTimeZones"/>).
  /// </param>
  public static FusedItem Fuse(string minnexItemId, IReadOnlyList<FusionCopy> copies, FusionIntent intent, IReadOnlyList<FusionLookAlike> lookAlikes, Func<double, double, string?>? zoneAt = null, VisualCopyWeights? weights = null)
  {
    ArgumentNullException.ThrowIfNull(copies);
    ArgumentNullException.ThrowIfNull(intent);
    ArgumentNullException.ThrowIfNull(lookAlikes);
    if (copies.Count == 0)
    {
      throw new ArgumentException("A minnex item has at least one file copy.", nameof(copies));
    }

    var (roles, values, scorings, scores, canonical) = Shown(copies, intent, weights);
    var merged = FileCopyMerge.Merge(values, scores);
    var mergedTime = copies.Any(copy => copy.Facts is not null)
        ? CopyCaptureTimes.Merge(
            copies.Select(copy => new CopyCaptureTime(copy.FileCopyId, copy.Facts?.Time ?? FileCaptureTime.None, copy.Facts?.Origin == CaptureOrigins.Camera, copy.SetAside)).ToArray())
        : null;
    if (mergedTime?.Time.Local is null)
    {
      mergedTime = null;
    }

    var byId = copies.ToDictionary(copy => copy.FileCopyId, StringComparer.Ordinal);
    var mergedCopy = mergedTime is null ? null : byId[mergedTime.CopyId];
    var cameraMoment = mergedTime is not null && mergedTime.Time.IsCameraMoment && mergedCopy!.Facts?.Origin == CaptureOrigins.Camera ? mergedTime.Time : null;
    var (time, lentBy, lentCosine) = EffectiveTime(mergedTime, intent, lookAlikes, cameraMoment is not null);
    var location = FusedLocationOf(merged.Position, intent.Place);
    var zone = location is { StandIn: false } && zoneAt is not null ? zoneAt(location.Latitude, location.Longitude) : null;
    if (zone is not null)
    {
      // Only the item's own merged moment can be on the UTC clock; a user's or a look-alike's time is a wall clock.
      var ownUtc = mergedTime is { Time: { IsUtc: true, StandIn: false } } && time.Source != CaptureTimeSource.User && lentBy is null;
      time = CaptureTimeZones.Apply(time, zone, ownUtc);
    }

    var shown = byId[canonical.ShownFileCopyId];
    var cameraCopy = merged.Camera is { } camera ? byId[camera.FromFileCopyId] : null;
    var pool = ActivePool(values);
    var scorePick = CanonicalCopies.ScorePick(pool, scores);
    var profileCopy = cameraCopy ?? byId[scorePick ?? canonical.CanonicalFileCopyId];
    var countedCopies = copies.Where(copy => roles[copy.FileCopyId] is not (FileCopyRole.MotionClip or FileCopyRole.RawSource)).ToArray();
    var raw = copies.FirstOrDefault(copy => roles[copy.FileCopyId] == FileCopyRole.RawSource);
    var givers = MergedValueGivers(byId, pool, scores);
    return new FusedItem(
        minnexItemId,
        canonical,
        roles,
        mergedTime,
        mergedTime is null ? null : TimeRule(mergedTime, byId),
        merged.Position,
        merged.Camera,
        time,
        location,
        cameraMoment?.Local,
        cameraMoment?.OffsetMinutes,
        lentBy,
        lentCosine,
        profileCopy.Facts?.SourceKey,
        IsVideo(shown),
        intent.Scan || (!intent.ScanRejected && (profileCopy.Facts?.SourceKind == "scan" || profileCopy.Facts?.Origin == CaptureOrigins.Scan)),
        raw?.FileCopyId ?? scorePick ?? canonical.CanonicalFileCopyId,
        countedCopies.Length,
        copies.Where(copy => copy.ContentHash is not null).GroupBy(copy => copy.ContentHash, StringComparer.Ordinal).Any(group => group.Count() > 1),
        copies.Count(copy => copy.SetAside),
        Math.Max(1, countedCopies.Select(copy => copy.Facts?.Format ?? copy.FileFormat).Distinct(StringComparer.Ordinal).Count()),
        MinnexItemFileName.Resolve(copies),
        MinnexItemFolder.Resolve(copies),
        givers.Pixels,
        givers.Duration,
        givers.Settings,
        zone,
        copies.Count >= 2 ? scorings : EmptyScores);
  }

  /// <summary>Whether the shown file copy is a video.</summary>
  public static bool IsVideo(FusionCopy shown) => shown.Facts?.IsVideo ?? false;

  /// <summary>How the choice of the visual copy is written in stored records and provenance.</summary>
  public static string ChosenByName(CanonicalCopyChooser chosenBy) => chosenBy == CanonicalCopyChooser.User ? "user" : "score";

  /// <summary>The <c>canonical</c> node of provenance: the visual copy, who chose it, and the copy whose pixels show.</summary>
  public static JsonObject CanonicalProvenance(CanonicalCopyChoice canonical) => new()
  {
    ["fileCopyId"] = canonical.CanonicalFileCopyId,
    ["chosenBy"] = ChosenByName(canonical.ChosenBy),
    ["shownFileCopyId"] = canonical.ShownFileCopyId,
  };

  private static FileCopyValues[] ActivePool(IReadOnlyList<FileCopyValues> values) =>
      values.Any(value => !value.SetAside) ? values.Where(value => !value.SetAside).ToArray() : values.ToArray();

  /// <summary>
  /// The file copies the pixel size, the duration and the camera settings come from, among the copies not set aside (or
  /// all when every one is): the pixel size and the duration from the copy the quality score picks of those that have one
  /// (a Live Photo clip never gives the duration), the five settings as one set from the copy with the most of them, of
  /// copies with as many the first by quality score. Null where no copy has the value.
  /// </summary>
  private static (string? Pixels, string? Duration, string? Settings) MergedValueGivers(
      IReadOnlyDictionary<string, FusionCopy> byId,
      FileCopyValues[] pool,
      IReadOnlyDictionary<string, double> scores)
  {
    ResolvedCopyValues? Of(FileCopyValues value) => byId[value.FileCopyId].Values;
    var pixels = CanonicalCopies.ScorePick(pool.Where(value => Of(value) is { Width: > 0, Height: > 0 }).ToArray(), scores);
    var duration = CanonicalCopies.ScorePick(pool.Where(value => Of(value) is { DurationSeconds: > 0 }).ToArray(), scores);
    int SettingsOf(FileCopyValues value) => Of(value) is { } own
        ? new object?[] { own.Aperture, own.ExposureTime, own.Iso, own.FocalLength, own.FlashFired }.Count(setting => setting is not null)
        : 0;
    var settings = CanonicalCopies.ScoreOrder(pool, scores)
        .Where(value => SettingsOf(value) > 0)
        .OrderByDescending(SettingsOf)
        .FirstOrDefault()?.FileCopyId;
    return (pixels, duration, settings);
  }

  /// <summary>
  /// The file copy that shows a minnex item, as <see cref="Fuse"/> chooses it: the user's choice, else the scored copy
  /// with the highest weighted quality score. The copies need not be of one minnex item: of the files of several, it is
  /// the one that would show them as one photo chosen afresh.
  /// </summary>
  public static CanonicalCopyChoice ChooseCanonical(IReadOnlyList<FusionCopy> copies, FusionIntent intent, VisualCopyWeights? weights = null)
  {
    ArgumentNullException.ThrowIfNull(copies);
    ArgumentNullException.ThrowIfNull(intent);
    if (copies.Count == 0)
    {
      throw new ArgumentException("A minnex item has at least one file copy.", nameof(copies));
    }

    return Shown(copies, intent, weights).Canonical;
  }

  private static (
      IReadOnlyDictionary<string, FileCopyRole?> Roles,
      FileCopyValues[] Values,
      IReadOnlyDictionary<string, VisualCopyScoring> Scorings,
      IReadOnlyDictionary<string, double> Scores,
      CanonicalCopyChoice Canonical) Shown(IReadOnlyList<FusionCopy> copies, FusionIntent intent, VisualCopyWeights? weights = null)
  {
    var roles = RolesOf(copies);
    var values = copies.Select(copy => ValuesOf(copy, roles[copy.FileCopyId])).ToArray();
    var scorings = VisualCopyScore.Of(values, weights ?? VisualCopyWeights.Default);
    var scores = scorings.ToDictionary(pair => pair.Key, pair => pair.Value.Score, StringComparer.Ordinal);
    var userChoice = intent.CanonicalChoice is { } chosen && copies.Any(copy => copy.FileCopyId == chosen) ? chosen : null;
    return (roles, values, scorings, scores, CanonicalCopies.Choose(ShowCandidates(copies, values, userChoice), scores, userChoice));
  }

  /// <summary>
  /// The file copies that can show a minnex item: of the showable copies with the same bytes only one, which stands for
  /// them all. Their pixels are the same, so a copy of the bytes never changes the file the photo shows: the canonical
  /// copy stands for them while it is present and not set aside, else the first found that is; set aside and a missing
  /// file still move it. With none of them present and in use, the first that is in use stands for them, then the first
  /// present, the canonical copy first. A copy the user chose can always show it.
  /// </summary>
  private static FileCopyValues[] ShowCandidates(IReadOnlyList<FusionCopy> copies, IReadOnlyList<FileCopyValues> values, string? userChoice)
  {
    var byId = copies.ToDictionary(copy => copy.FileCopyId, StringComparer.Ordinal);
    var standsFor = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var value in values
        .Where(value => value.CanShow && byId[value.FileCopyId].ContentHash is not null)
        .OrderBy(value => (value.Present, value.SetAside) switch { (true, false) => 0, (false, false) => 1, (true, true) => 2, _ => 3 })
        .ThenBy(value => byId[value.FileCopyId].Canonical ? 0 : 1)
        .ThenBy(value => value.FoundOrder))
    {
      standsFor.TryAdd(byId[value.FileCopyId].ContentHash!, value.FileCopyId);
    }

    return values
        .Where(value => value.FileCopyId == userChoice || byId[value.FileCopyId].ContentHash is not { } hash || !standsFor.TryGetValue(hash, out var standIn) || standIn == value.FileCopyId)
        .ToArray();
  }

  /// <summary>
  /// The capture role each file copy plays now, or null for none. A role holds only while its
  /// partner is in the minnex item: a Live Photo clip and its still, a RAW source and its processed
  /// still. A copy whose partner left (split off by the user) plays no role any more.
  /// </summary>
  public static IReadOnlyDictionary<string, FileCopyRole?> RolesOf(IReadOnlyList<FusionCopy> copies)
  {
    var stored = copies.ToDictionary(copy => copy.FileCopyId, copy => ParseRole(copy.CaptureRole), StringComparer.Ordinal);
    bool Has(FileCopyRole role) => stored.Values.Any(value => value == role);
    return stored.ToDictionary(
        pair => pair.Key,
        pair => pair.Value switch
        {
          FileCopyRole.MotionClip when Has(FileCopyRole.Still) => FileCopyRole.MotionClip,
          FileCopyRole.Still when Has(FileCopyRole.MotionClip) => FileCopyRole.Still,
          FileCopyRole.RawSource when Has(FileCopyRole.ProcessedStill) => FileCopyRole.RawSource,
          FileCopyRole.ProcessedStill when Has(FileCopyRole.RawSource) => FileCopyRole.ProcessedStill,
          _ => (FileCopyRole?)null,
        },
        StringComparer.Ordinal);
  }

  /// <summary>The stored name of a capture role; null for none.</summary>
  public static string? RoleName(FileCopyRole? role) => role switch
  {
    FileCopyRole.Still => "still",
    FileCopyRole.ProcessedStill => "processed_still",
    FileCopyRole.MotionClip => "motion_clip",
    FileCopyRole.RawSource => "raw_source",
    _ => null,
  };

  /// <summary>A stored capture role; null for none or an unknown name.</summary>
  public static FileCopyRole? ParseRole(string? role) => role switch
  {
    "still" => FileCopyRole.Still,
    "motion_clip" => FileCopyRole.MotionClip,
    "raw_source" => FileCopyRole.RawSource,
    "processed_still" => FileCopyRole.ProcessedStill,
    _ => null,
  };

  public static CopyOrigin OriginOf(string? origin) => origin switch
  {
    CaptureOrigins.Camera => CopyOrigin.Camera,
    CaptureOrigins.Social => CopyOrigin.SavedFromApp,
    CaptureOrigins.Screenshot => CopyOrigin.Screenshot,
    CaptureOrigins.Scan => CopyOrigin.Scan,
    _ => CopyOrigin.None,
  };

  /// <summary>
  /// The values a file copy offers: its upright pixel size, origin, role, time, GPS and camera. A still whose large
  /// preview is smaller than the size its metadata gives holds no more than that preview: a copy saved smaller can keep
  /// the original's size in its metadata.
  /// </summary>
  public static FileCopyValues ValuesOf(FusionCopy copy, FileCopyRole? role)
  {
    var isRaw = role == FileCopyRole.RawSource || copy.Facts?.IsRaw == true;
    var (width, height) = PixelsOf(copy);
    if (!isRaw && copy.PreviewLongEdge is > 0 and var decoded && decoded < PreviewLimit && Math.Max(width, height) > decoded)
    {
      var scale = decoded / (double)Math.Max(width, height);
      (width, height) = ((int)Math.Round(width * scale), (int)Math.Round(height * scale));
    }

    return new FileCopyValues
    {
      FileCopyId = copy.FileCopyId,
      FoundOrder = copy.FoundOrder,
      Size = copy.Size,
      Format = copy.Facts?.Format ?? copy.FileFormat,
      EvidencePath = copy.EvidencePath,
      Evidence = copy.Evidence,
      Width = width,
      Height = height,
      Origin = OriginOf(copy.Facts?.Origin),
      Role = role ?? FileCopyRole.Still,
      IsRaw = isRaw,
      SetAside = copy.SetAside,
      Present = copy.Present,
      Time = CopyTimeOf(copy.Facts?.Time),
      Position = copy.Values is { Latitude: { } latitude, Longitude: { } longitude } ? new CopyPosition(latitude, longitude) : null,
      Make = Clean(copy.Values?.CameraMake),
      Model = Clean(copy.Values?.CameraModel),
      Lens = Clean(copy.Values?.LensModel),
    };
  }

  /// <summary>The largest preview the engine makes: a smaller one shows the whole picture.</summary>
  private static readonly int PreviewLimit = ThumbnailTiers.MaxDimension(ThumbnailTiers.Large);

  /// <summary>The decoded pixel size after orientation: the capture profile's, else the resolved size turned by its orientation.</summary>
  public static (int Width, int Height) PixelsOf(FusionCopy copy)
  {
    if (copy.Facts is { Width: > 0, Height: > 0 } facts)
    {
      return (facts.Width!.Value, facts.Height!.Value);
    }

    return copy.Values is { Width: > 0, Height: > 0 } values
        ? ThumbnailGeometry.CorrectDimensions(values.Width!.Value, values.Height!.Value, values.Orientation)
        : (0, 0);
  }

  /// <summary>
  /// A file copy's own time as the copy merge reads it. Only a real moment counts as a time of day:
  /// a date without a time and a stand-in are date evidence.
  /// </summary>
  public static CopyTime? CopyTimeOf(FileCaptureTime? time)
  {
    if (time?.Local is not { Length: >= 10 } local || time.Source == CaptureTimeSource.None)
    {
      return null;
    }

    if (!DateTime.TryParse(local, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
    {
      return null;
    }

    var source = time.Source switch
    {
      CaptureTimeSource.Sidecar => CopyTimeSource.Sidecar,
      CaptureTimeSource.FileName => CopyTimeSource.FileName,
      CaptureTimeSource.Folder => CopyTimeSource.Folder,
      CaptureTimeSource.FileDate => CopyTimeSource.FileDate,
      _ => CopyTimeSource.Camera,
    };
    return new CopyTime(parsed, time.Subsecond, source, time.StandIn || time.Precision != CapturePrecision.Datetime);
  }

  /// <summary>
  /// How the merged time was chosen: a moment the camera recorded in a camera file (<c>camera_time</c>), only a
  /// stand-in (<c>stand_in_time</c>), else the oldest trustworthy time of another file (<c>earliest_time</c>).
  /// </summary>
  private static string TimeRule(MergedCaptureTime merged, IReadOnlyDictionary<string, FusionCopy> byId)
  {
    var camera = merged.Time.IsCameraMoment && byId[merged.CopyId].Facts?.Origin == CaptureOrigins.Camera;
    return camera ? "camera_time" : merged.Time.StandIn ? "stand_in_time" : "earliest_time";
  }

  /// <summary>
  /// The user's time wins, but for a rough date a rough sort gave in bulk: a time of the photo's own beats that one
  /// (<see cref="OwnEvidence.BeatsBulkDate"/>), so an exact time that arrives later (a copy's camera time) replaces it.
  /// Otherwise a stand-in time, or a time from the file's own date, takes the camera time of the most similar
  /// near-identical look-alike: taken the same day at cosine 0.95 or more, or, for a file date, at 0.97 or more on any
  /// day. "Not this time" stops it. Otherwise the merged time. "Keep the date only" is a flag on whichever time applies:
  /// it changes neither the time nor its source.
  /// </summary>
  /// <param name="recordedMoment">Whether the merged time is a moment the camera recorded in a camera file.</param>
  public static (FusedCaptureTime Time, string? LentBy, float? LentCosine) EffectiveTime(MergedCaptureTime? merged, FusionIntent intent, IReadOnlyList<FusionLookAlike> lookAlikes, bool recordedMoment = false)
  {
    var own = merged?.Time;
    var keepDateOnly = intent.Time?.Kind == "date_kept";
    if (intent.Time is { Kind: not "date_kept" } user)
    {
      if (user.FromSort)
      {
        var ownTime = EffectiveTime(merged, intent with { Time = null }, lookAlikes, recordedMoment);
        if (OwnEvidence.BeatsBulkDate(ownTime.Time, recordedMoment))
        {
          return ownTime;
        }
      }

      return (UserTime(user, own), null, null);
    }

    if (own is not null && !intent.TimeRejected && (own.StandIn || own.Source == CaptureTimeSource.FileDate) && own.LocalDate is { } day)
    {
      foreach (var lookAlike in lookAlikes.OrderByDescending(other => other.Cosine).ThenBy(other => other.MinnexItemId, StringComparer.Ordinal))
      {
        if (lookAlike.Cosine < SameDayLendingCosine)
        {
          break;
        }

        if (lookAlike.CameraMoment is not { Length: >= 19 } moment)
        {
          continue;
        }

        var sameDay = string.CompareOrdinal(moment, 0, day, 0, 10) == 0;
        if (sameDay || (own.Source == CaptureTimeSource.FileDate && lookAlike.Cosine >= AnyDayLendingCosine))
        {
          var lent = new FusedCaptureTime(
              moment,
              lookAlike.CameraMomentOffset,
              CapturePrecision.Datetime,
              CaptureTimeSource.Copy,
              lookAlike.MinnexItemId,
              SortKeyOf(moment, CapturePrecision.Datetime),
              null,
              null,
              null,
              own.FolderMonth,
              moment.Length > 20 ? moment[20..] : null,
              keepDateOnly);
          return (lent, lookAlike.MinnexItemId, lookAlike.Cosine);
        }
      }
    }

    if (own is null)
    {
      return (new FusedCaptureTime(null, null, CapturePrecision.Unknown, CaptureTimeSource.None, null, null, null, null, null, null, null, keepDateOnly), null, null);
    }

    return (new FusedCaptureTime(
        own.Local,
        own.OffsetMinutes,
        own.Precision,
        own.Source,
        merged!.CopyId,
        SortKeyOf(own.Local, own.Precision),
        null,
        null,
        null,
        own.FolderMonth,
        own.Subsecond,
        keepDateOnly), null, null);
  }

  private static FusedCaptureTime UserTime(UserCaptureTime user, FileCaptureTime? own)
  {
    var from = user.SourceFileCopyId ?? user.SourceMinnexItemId;
    switch (user.Kind)
    {
      case "datetime" when user.LocalDateTime is { } local:
        return new FusedCaptureTime(local, null, CapturePrecision.Datetime, CaptureTimeSource.User, from, SortKeyOf(local, CapturePrecision.Datetime), null, null, null, own?.FolderMonth, null, false);
      case "date" when user.Date is { } date:
        return new FusedCaptureTime(date, null, CapturePrecision.Date, CaptureTimeSource.User, from, SortKeyOf(date, CapturePrecision.Date), null, null, null, own?.FolderMonth, null, false);
      case "rough" when user.Rough is { } rough:
        return new FusedCaptureTime(rough.MomentText, null, rough.Precision, CaptureTimeSource.User, from, CaptureSortKey.From(rough.OrderedMoment), rough, user.AgePersonId, user.AgeMonths, own?.FolderMonth, null, false);
      default:
        throw new InvalidOperationException($"The capture time intent of kind '{user.Kind}' has no value.");
    }
  }

  /// <summary>
  /// The capture order key of an effective time: its day and time of day; a day without a time
  /// sorts after the times of that day; a rough date at its representative moment.
  /// </summary>
  public static long? SortKeyOf(string? local, string precision)
  {
    if (local is not { Length: >= 10 } || !DateOnly.TryParseExact(local[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
    {
      return null;
    }

    if (precision == CapturePrecision.Date)
    {
      return CaptureSortKey.From(day, null);
    }

    return local.Length >= 19 && DateTime.TryParse(local, CultureInfo.InvariantCulture, DateTimeStyles.None, out var moment)
        ? CaptureSortKey.From(moment)
        : CaptureSortKey.From(day, null);
  }

  /// <summary>The user's spot, else the merged GPS. An area (a rough place) is no position: the GPS, if any, stays.</summary>
  private static FusedLocation? FusedLocationOf(CopyMergedValue<CopyPosition>? position, UserPlace? place)
  {
    if (place is { RadiusM: null })
    {
      return new FusedLocation(place.Latitude, place.Longitude, "user", place.UserPlaceId ?? place.PlaceId ?? place.SourceFileCopyId, false);
    }

    return position is null
        ? null
        : new FusedLocation(position.Value.Latitude, position.Value.Longitude, "gps", position.FromFileCopyId, position.Value.IsStandIn);
  }

  /// <summary>
  /// Where each value came from, for the photo view's source lines and the compare view's "used"
  /// marks: the file copy, its revision and the rule, per merged value; and the version of the rules
  /// the time was chosen by (<c>timeRules</c>, <see cref="CopyCaptureTimes.RulesVersion"/>).
  /// </summary>
  public static JsonObject Provenance(FusedItem item, IReadOnlyDictionary<string, FusionCopy> copies)
  {
    JsonObject From(string fileCopyId, string rule) => new()
    {
      ["fileCopyId"] = fileCopyId,
      ["revisionId"] = copies.TryGetValue(fileCopyId, out var copy) ? copy.RevisionId : null,
      ["rule"] = rule,
    };

    var document = new JsonObject
    {
      ["canonical"] = CanonicalProvenance(item.Canonical),
    };
    if (item.MergedTime is { } time)
    {
      document["capturedAt"] = From(time.CopyId, item.MergedTimeRule ?? "earliest_time");
    }

    if (item.Position is { } position)
    {
      document["location"] = From(position.FromFileCopyId, position.Rule == CopyMergeRule.PrecisePosition ? "precise_position" : "stand_in_position");
    }

    if (item.Camera is { } camera)
    {
      document["camera"] = From(camera.FromFileCopyId, "most_specific_camera");
      if (camera.Value.LensFromFileCopyId is { } lensFrom)
      {
        document["lens"] = From(lensFrom, "most_specific_lens");
      }
    }

    if (item.PixelsFileCopyId is { } pixels)
    {
      document["pixelSize"] = From(pixels, "highest_quality");
    }

    if (item.DurationFileCopyId is { } duration)
    {
      document["duration"] = From(duration, "highest_quality");
    }

    if (item.SettingsFileCopyId is { } settings)
    {
      document["cameraSettings"] = From(settings, "most_settings");
    }

    if (item.TimeZone is { } zone)
    {
      document["timeZone"] = zone;
    }

    if (item.LentByLookAlike is { } lentBy)
    {
      document["lentTime"] = new JsonObject { ["minnexItemId"] = lentBy, ["cosine"] = Math.Round(item.LentCosine ?? 0, 4) };
    }

    document["fileName"] = From(item.FileName.FromFileCopyId, item.FileName.Rule);
    var folderSource = From(item.Folder.FromFileCopyId, item.Folder.Rule);
    if (item.Folder.RemovedSyncRoot is { } removedSyncRoot)
    {
      folderSource["removedSyncRoot"] = removedSyncRoot;
    }

    document["folder"] = folderSource;
    document["timeRules"] = CopyCaptureTimes.RulesVersion;
    return document;
  }

  private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
