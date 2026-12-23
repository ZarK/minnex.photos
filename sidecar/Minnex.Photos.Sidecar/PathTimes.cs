using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The verdicts the library reaches about a group of path dates from the camera times of its own
/// files. A folder group is the sibling date folders of one source under one parent (all day
/// folders of one year/month/day tree share one group); a name group is the files of one folder
/// whose names one catalog layout reads.
/// </summary>
public static class PathTimeVerdicts
{
  /// <summary>Too few files with a camera time to judge: the catalog prior decides.</summary>
  public const string Unverified = "unverified";

  /// <summary>Folder days that are capture days (at least 9 in 10 on the camera day or beside it near midnight).</summary>
  public const string Capture = "capture";

  /// <summary>Folder dates mostly later than the camera times: import, upload, copy or backup dates.</summary>
  public const string Import = "import";

  /// <summary>Folder dates mostly earlier than the camera times: album or event start dates.</summary>
  public const string Album = "album";

  /// <summary>Folder dates that are the capture day only sometimes.</summary>
  public const string Mixed = "mixed";

  /// <summary>Leading numbers of the group equal their camera times.</summary>
  public const string Proven = "proven";

  /// <summary>Leading numbers or name times of the group disagree with their camera times.</summary>
  public const string Refuted = "refuted";

  /// <summary>A leading number of the group cannot be a time and no camera time proves the group: all its numbers are counters.</summary>
  public const string Veto = "veto";

  /// <summary>Name times of the group come after their camera times: save, send or upload times.</summary>
  public const string Event = "event";

  /// <summary>The fewest files with a camera time that judge a group.</summary>
  public const int MinimumCompared = 5;

  /// <summary>The share that makes folder days capture days, and name times capture times.</summary>
  public const double CaptureShare = 0.9;

  /// <summary>The share of later (or earlier) folder dates that makes a group import (or album) dates.</summary>
  public const double BoundShare = 0.5;

  /// <summary>The share of later name times that makes names event times.</summary>
  public const double EventShare = 0.8;

  /// <summary>A verdict changes only when its share moves this far beyond the threshold.</summary>
  public const double Hysteresis = 0.05;

  /// <summary>The fewest pairs of leading number and camera time that prove or refute a group.</summary>
  public const int MinimumTokenPairs = 2;

  /// <summary>The verdict of a whole-hour offset between leading numbers and camera times.</summary>
  public static string Offset(int hours) => string.Create(CultureInfo.InvariantCulture, $"offset:{hours:+0;-0}");

  /// <summary>The hours of an offset verdict; null for any other verdict.</summary>
  public static int? OffsetHours(string verdict) =>
      verdict.StartsWith("offset:", StringComparison.Ordinal) && int.TryParse(verdict.AsSpan(7), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var hours) ? hours : null;

  /// <summary>The day verdict of a folder group, moving away from <paramref name="previous"/> only past the hysteresis.</summary>
  public static string Day(PathTimeCounts counts, string previous)
  {
    ArgumentNullException.ThrowIfNull(counts);
    if (counts.Compared < MinimumCompared)
    {
      return Unverified;
    }

    double Need(string verdict, double threshold) =>
        previous == verdict ? threshold - Hysteresis : previous == Unverified ? threshold : threshold + Hysteresis;
    double compared = counts.Compared;
    if ((counts.Same + counts.Adjacent) / compared >= Need(Capture, CaptureShare))
    {
      return Capture;
    }

    if (counts.Later / compared >= Need(Import, BoundShare))
    {
      return Import;
    }

    return counts.Earlier / compared >= Need(Album, BoundShare) ? Album : Mixed;
  }

  /// <summary>
  /// The verdict on the leading numbers of a folder group: proven when at least two pairs agree and
  /// 9 in 10 do; proven with a whole-hour offset when 9 in 10 share one; refuted when fewer than
  /// half agree; a veto when a number cannot be a time and nothing proves the group.
  /// </summary>
  /// <param name="offsetMode">The most common whole-hour offset of the group's pairs and how many pairs share it.</param>
  public static string Token(PathTimeCounts counts, (int Hours, long Pairs)? offsetMode)
  {
    ArgumentNullException.ThrowIfNull(counts);
    if (counts.TokenAgree >= MinimumTokenPairs && counts.TokenAgree >= CaptureShare * counts.TokenCompared)
    {
      return Proven;
    }

    if (offsetMode is { Hours: not 0 } mode && counts.TokenCompared >= MinimumTokenPairs && mode.Pairs >= MinimumTokenPairs && mode.Pairs >= CaptureShare * counts.TokenCompared)
    {
      return Offset(mode.Hours);
    }

    if (counts.TokenCompared >= MinimumTokenPairs && counts.TokenAgree < 0.5 * counts.TokenCompared)
    {
      return Refuted;
    }

    return counts.InvalidTokens > 0 ? Veto : Unverified;
  }

  /// <summary>
  /// The verdict on the name times of a name group, moving away from <paramref name="previous"/>
  /// only past the hysteresis: capture times when 9 in 10 are within the layout's window; event
  /// times (save, send, upload) when 8 in 10 come after the camera time; refuted when fewer than
  /// half match within the window or a whole number of quarter hours off; mixed otherwise.
  /// </summary>
  public static string Name(PathTimeCounts counts, string previous)
  {
    ArgumentNullException.ThrowIfNull(counts);
    if (counts.Compared < MinimumCompared)
    {
      return Unverified;
    }

    double Need(string verdict, double threshold) =>
        previous == verdict ? threshold - Hysteresis : previous == Unverified ? threshold : threshold + Hysteresis;
    double compared = counts.Compared;
    if (counts.Same / compared >= Need(Capture, CaptureShare))
    {
      return Capture;
    }

    if (counts.Later / compared >= Need(Event, EventShare))
    {
      return Event;
    }

    // Names a whole number of quarter hours off (a tool that wrote another zone) still name the
    // capture: only names that mostly match neither way are refuted.
    return (counts.Same + counts.Adjacent) / compared < 0.5 ? Refuted : Mixed;
  }

  /// <summary>Every day verdict.</summary>
  public static IReadOnlyList<string> DayVerdicts { get; } = new[] { Unverified, Capture, Import, Album, Mixed };

  /// <summary>Every name verdict.</summary>
  public static IReadOnlyList<string> NameVerdicts { get; } = new[] { Unverified, Capture, Event, Refuted, Mixed };

  /// <summary>Every leading-number verdict, offsets of up to 14 hours included.</summary>
  public static IReadOnlyList<string> TokenVerdicts { get; } =
      new[] { Unverified, Proven, Refuted, Veto }.Concat(Enumerable.Range(-14, 29).Where(hours => hours != 0).Select(Offset)).ToArray();
}

/// <summary>
/// The counts of one group, taken from its members as they are resolved: files compared with their
/// camera time by class, and the leading numbers of a folder group.
/// </summary>
/// <param name="Compared">Members with a camera time: folder groups compare days, name groups times.</param>
/// <param name="Same">Folder: the camera day. Name: within the layout's expected window.</param>
/// <param name="Adjacent">Folder: a day off, within 3 hours of midnight. Name: a whole number of quarter hours off.</param>
/// <param name="Later">Folder: dated later than the camera time. Name: after it.</param>
/// <param name="Earlier">Folder: dated earlier than the camera time. Name: before it.</param>
public sealed record PathTimeCounts(long Compared, long Same, long Adjacent, long Later, long Earlier, long Tokens, long InvalidTokens, long TokenCompared, long TokenAgree)
{
  public static PathTimeCounts Empty { get; } = new(0, 0, 0, 0, 0, 0, 0, 0, 0);
}

/// <summary>The stored state of one group: its counts and verdicts.</summary>
public sealed record PathTimeUnit(string Key, PathTimeCounts Counts, string DayVerdict, string TokenVerdict, string NameVerdict)
{
  public static PathTimeUnit None(string key) => new(key, PathTimeCounts.Empty, PathTimeVerdicts.Unverified, PathTimeVerdicts.Unverified, PathTimeVerdicts.Unverified);
}

/// <summary>What the checks of a path date read: group states, folder series and camera proofs.</summary>
public interface IPathTimeLookup
{
  /// <summary>The state of a group; <see cref="PathTimeUnit.None"/> for a group without members.</summary>
  PathTimeUnit Unit(string unitKey);

  /// <summary>The leading-number series of one folder of a source folder.</summary>
  SeriesCheck Series(string sourceFolderId, string folderKey, DateOnly? folderDay);

  /// <summary>True when the camera is proven to write its capture time as the leading number.</summary>
  bool CameraProven(string cameraKey);
}

/// <summary>The file facts a path reading needs besides the path.</summary>
/// <param name="SourceFolderId">The source folder of the file copy; empty when not known.</param>
/// <param name="FolderKey">The folder key of the file copy in its source folder.</param>
/// <param name="Make">The camera make of the file's own evidence.</param>
/// <param name="CameraKey">The camera of the file's own evidence (<see cref="CameraQuirks.CameraKey(string?, string?)"/>).</param>
/// <param name="SidecarTypes">The sidecar types that sit with the file.</param>
public sealed record PathTimeFacts(string SourceFolderId, string FolderKey, string? Make, string? CameraKey, IReadOnlyCollection<string> SidecarTypes)
{
  public static PathTimeFacts Unknown { get; } = new(string.Empty, string.Empty, null, null, Array.Empty<string>());
}

/// <summary>How a date read from a file name enters the candidates.</summary>
public enum NameUse
{
  None,

  /// <summary>A capture candidate.</summary>
  Capture,

  /// <summary>A bound: the photo was taken on or before it.</summary>
  Bound,

  /// <summary>Kept in the candidates, never chosen: the group's camera times refute the layout.</summary>
  Refuted,
}

/// <summary>
/// What the path of one file says about its capture time, read with the checks of its groups: the
/// file-name date and how it is used, the folder date and how it is used, and the leading number
/// of the name with the time of day it gives (when it gives one).
/// </summary>
/// <param name="TimeDecision">Why the leading number gives a time or not: <c>series</c>, <c>context</c>, <c>context_offset</c>, <c>camera</c>, or a reason it does not.</param>
public sealed record PathTimeReading(
    NameDate? Name,
    string? NameUnit,
    PathTimeUnit? NameState,
    NameUse NameUse,
    FolderDate? Folder,
    string? FolderUnit,
    PathTimeUnit? FolderState,
    FolderUse FolderUse,
    FileNameTimes.LeadingToken? Token,
    SeriesCheck? Series,
    LeadingTimeUse? Time,
    string? TimeDecision)
{
  public static PathTimeReading Empty { get; } = new(null, null, null, NameUse.None, null, null, null, FolderUse.None, null, null, null, null);

  /// <summary>True when the path says nothing: no dated name, no folder date and no leading number.</summary>
  public bool IsEmpty => Name?.Moment is null && Folder is null && Token is null;

  /// <summary>The candidates the path gives, in order: the file-name date, then the folder date.</summary>
  public IReadOnlyList<RawMetadataFieldWrite> Candidates(string evidencePath, IReadOnlyCollection<string>? sidecarTypes = null)
  {
    var fields = new List<RawMetadataFieldWrite>(3);
    if (Name is { Moment: not null } name)
    {
      switch (NameUse)
      {
        case NameUse.Capture:
          fields.AddRange(FilenameDateParser.Candidates(name, evidencePath, sidecarTypes));
          break;
        case NameUse.Bound:
          fields.AddRange(FilenameDateParser.Candidates(name, evidencePath, sidecarTypes, asBound: true));
          break;
        case NameUse.Refuted:
          // The layout's own date is refuted; an original name kept inside the name is its own evidence.
          fields.AddRange(FilenameDateParser.Candidates(name, evidencePath, sidecarTypes).Select((field, index) => index == 0 ? field with { Source = field.Source + NameDatePrecision.RefutedQualifier, ConfidenceHint = 0.0 } : field));
          break;
      }
    }

    if (Folder is { } folder)
    {
      fields.AddRange(FolderDateParser.Candidates(folder, evidencePath, FolderUse, Time));
    }

    return fields;
  }
}

/// <summary>
/// Reads the path of one file with the checks of its groups (<see cref="IPathTimeLookup"/>), and
/// compares the path with the file's camera time once it is resolved. The rules:
/// <list type="bullet">
/// <item>A folder group whose camera times say import dates gives only a bound; so does an Apple
/// Photos import session and a folder whose name says copy, backup, download or upload (until
/// the group proves capture days). Album and mixed groups keep their dates out of conflicts.</item>
/// <item>A leading time joins only a day folder right above the file (card folders aside) in a
/// capture or unverified group (an album or mixed group only when its camera times prove the
/// numbers). A group whose camera times disagree with its numbers gives none; a group that
/// proves them gives every file its time, also a lone one; a proven camera does too. Otherwise the
/// file's folder must hold a series of at least three shots that all read as times and are no
/// counters, and no number of the group may be impossible as a time.</item>
/// <item>A file-name layout whose group shows save or upload times gives a bound; one whose
/// group's camera times disagree gives nothing that can be chosen.</item>
/// </list>
/// </summary>
public static class PathTimes
{
  /// <summary>The version of the rules and the catalog the members were read with.</summary>
  public static int RulesVersion => PathDateCatalog.Version;

  /// <summary>The certainty of a time that camera times prove, for the group or for the camera.</summary>
  public const double ProvenCertainty = 0.35;

  /// <summary>The certainty of a time that camera times prove with a whole-hour offset.</summary>
  public const double OffsetCertainty = 0.30;

  /// <summary>How far from midnight a camera time a day off still counts as the folder's day.</summary>
  public static readonly TimeSpan MidnightMargin = TimeSpan.FromHours(3);

  /// <summary>The path read without checks: every group unverified, no series and no proofs.</summary>
  public static PathTimeReading Unchecked(string evidencePath, PathTimeFacts? facts = null) =>
      Read(evidencePath, facts ?? PathTimeFacts.Unknown, NoLookup.Instance);

  /// <summary>Reads the path of one file with the checks of its groups.</summary>
  public static PathTimeReading Read(string evidencePath, PathTimeFacts facts, IPathTimeLookup lookup)
  {
    ArgumentNullException.ThrowIfNull(evidencePath);
    ArgumentNullException.ThrowIfNull(facts);
    ArgumentNullException.ThrowIfNull(lookup);
    var name = FilenameDateParser.Read(evidencePath, facts.Make, facts.SidecarTypes);
    string? nameUnit = null;
    PathTimeUnit? nameState = null;
    var nameUse = NameUse.None;
    if (name is { Moment: not null, Pattern.GivesDate: true })
    {
      nameUnit = UnitKey("n", facts.SourceFolderId, facts.FolderKey, name.Pattern.Id + (name.Variant is { } variant ? "." + variant : string.Empty));
      nameState = lookup.Unit(nameUnit);
      nameUse = !name.Pattern.IsCapture || nameState.NameVerdict == PathTimeVerdicts.Event ? NameUse.Bound
          : nameState.NameVerdict == PathTimeVerdicts.Refuted ? NameUse.Refuted
          : NameUse.Capture;
    }

    var folder = FolderDateParser.Find(evidencePath);
    string? folderUnit = null;
    PathTimeUnit? folderState = null;
    var folderUse = FolderUse.None;
    if (folder is not null)
    {
      folderUnit = UnitKey("f", facts.SourceFolderId, folder.ContextPath, folder.Pattern.Id);
      folderState = lookup.Unit(folderUnit);
      folderUse = FolderUseOf(folder, folderState.DayVerdict);
    }

    var token = name is null ? FileNameTimes.Token(Path.GetFileName(evidencePath)) : null;
    SeriesCheck? series = null;
    LeadingTimeUse? time = null;
    string? decision = null;
    if (token is { Time: { } timeOfDay } leading)
    {
      (time, series, decision) = LeadingTime(leading, timeOfDay, folder, folderUse, folderState, facts, lookup);
    }

    return new PathTimeReading(name, nameUnit, nameState, nameUse, folder, folderUnit, folderState, folderUse, token, series, time, decision);
  }

  /// <summary>How a folder date is used under its group's day verdict.</summary>
  public static FolderUse FolderUseOf(FolderDate folder, string dayVerdict)
  {
    ArgumentNullException.ThrowIfNull(folder);
    if (folder.Pattern.Id is "apple-photos-masters" or "apple-photos-masters-year")
    {
      return FolderUse.Bound;
    }

    if (folder.Pattern.Id == "ymd-two-digit")
    {
      return dayVerdict == PathTimeVerdicts.Capture ? FolderUse.DayCapture : FolderUse.None;
    }

    return dayVerdict switch
    {
      PathTimeVerdicts.Import => FolderUse.Bound,
      PathTimeVerdicts.Capture => FolderUse.DayCapture,
      _ when folder.Bound => FolderUse.Bound,
      PathTimeVerdicts.Album => FolderUse.DayAlbum,
      PathTimeVerdicts.Mixed => FolderUse.DayMixed,
      _ => FolderUse.Day,
    };
  }

  private static (LeadingTimeUse? Time, SeriesCheck? Series, string Decision) LeadingTime(
      FileNameTimes.LeadingToken token, TimeSpan timeOfDay, FolderDate? folder, FolderUse folderUse, PathTimeUnit? state, PathTimeFacts facts, IPathTimeLookup lookup)
  {
    if (folder is not { IsDay: true, DirectlyAbove: true } || folderUse is FolderUse.None or FolderUse.Bound)
    {
      return (null, null, "no_day_folder");
    }

    var verdict = state?.TokenVerdict ?? PathTimeVerdicts.Unverified;
    var offset = PathTimeVerdicts.OffsetHours(verdict);
    if (folderUse is FolderUse.DayAlbum or FolderUse.DayMixed && verdict != PathTimeVerdicts.Proven && offset is null)
    {
      return (null, null, "album_or_mixed_group");
    }

    if (verdict == PathTimeVerdicts.Refuted)
    {
      return (null, null, PathTimeVerdicts.Refuted);
    }

    // The file's own folder decides first whether its numbers are counters, ids or dates: a proof
    // elsewhere in the group or of the camera never makes a counter a time. Only a folder with too
    // few shots for a series of its own takes a proof.
    var series = lookup.Series(facts.SourceFolderId, facts.FolderKey, DateOnly.FromDateTime(folder.Value));
    if (series.Rejection is { } rejection && rejection != SeriesCheck.Few)
    {
      return (null, series, "series_" + rejection);
    }

    if (verdict == PathTimeVerdicts.Proven)
    {
      return (new LeadingTimeUse(timeOfDay, token.Text, ProvenCertainty, "context", 0), series, "context");
    }

    if (offset is { } hours)
    {
      return (new LeadingTimeUse(timeOfDay, token.Text, OffsetCertainty, "context_offset", hours), series, "context_offset");
    }

    if (facts.CameraKey is { } cameraKey && lookup.CameraProven(cameraKey))
    {
      return (new LeadingTimeUse(timeOfDay, token.Text, ProvenCertainty, "camera", 0), series, "camera");
    }

    if (verdict == PathTimeVerdicts.Veto)
    {
      return (null, series, PathTimeVerdicts.Veto);
    }

    return series.Passes
        ? (new LeadingTimeUse(timeOfDay, token.Text, FileNameTimes.SeriesCertainty(series.Shots), "series", 0), series, "series")
        : (null, series, "series_" + series.Rejection);
  }

  /// <summary>
  /// The member row of one resolved revision: how its path compares with its camera time, the
  /// verdicts its resolution read, and the provenance of what the path gave. Null when the path
  /// says nothing and the capture time came from elsewhere.
  /// </summary>
  public static PathTimeMember? Member(DiscoveredFileRow file, PathTimeReading reading, FileCaptureTime captureTime)
  {
    ArgumentNullException.ThrowIfNull(file);
    ArgumentNullException.ThrowIfNull(reading);
    ArgumentNullException.ThrowIfNull(captureTime);
    // A capture time from an earlier path of the file copy still gets a row, so its rules version is known.
    if (reading.IsEmpty && captureTime.Source is not (CaptureTimeSource.FileName or CaptureTimeSource.Folder))
    {
      return null;
    }

    var camera = CameraMoment(captureTime);
    var dayClass = reading.Folder is { } folder && camera is { } cameraTime ? DayClass(folder, cameraTime.Local) : null;
    var nameClass = reading.NameUnit is not null && reading.Name is { Moment: { } nameMoment } name && camera is { } nameCamera
        ? NameClass(name, nameMoment, nameCamera.Local, nameCamera.OffsetMinutes)
        : null;
    string? tokenClass = null;
    int? tokenOffset = null;
    if (reading.Token is { Time: { } tokenTime } && camera is { } tokenCamera && reading.FolderUnit is not null)
    {
      (tokenClass, tokenOffset) = TokenClass(tokenTime, tokenCamera.Local.TimeOfDay);
    }

    var tokenUnit = reading.Token is not null ? reading.FolderUnit : null;
    return new PathTimeMember(
        file.RevisionId,
        file.FileCopyId,
        reading.FolderUnit,
        reading.Folder is null ? null : UnitLabel(reading.Folder),
        dayClass,
        reading.FolderState?.DayVerdict ?? (reading.FolderUnit is null ? null : PathTimeVerdicts.Unverified),
        tokenUnit is null ? null : reading.Token!.Value.Text,
        tokenUnit is null ? null : reading.Token!.Value.Time is not null,
        tokenClass,
        tokenOffset,
        tokenUnit is null ? null : reading.FolderState?.TokenVerdict ?? PathTimeVerdicts.Unverified,
        reading.NameUnit,
        reading.Name is { } labelled && reading.NameUnit is not null ? $"{labelled.Pattern.Id}{(labelled.Variant is { } variant ? "." + variant : string.Empty)} in {PathKeys.Split(file.RelativePath).Folder}" : null,
        nameClass,
        reading.NameUnit is null ? null : reading.NameState?.NameVerdict ?? PathTimeVerdicts.Unverified,
        PathTimes.RulesVersion,
        Provenance(reading, dayClass, nameClass, tokenClass, captureTime));
  }

  /// <summary>
  /// The camera time a path is compared with: a moment the camera recorded, not a stand-in, not a
  /// time a program saved the file, and not a UTC time (its wall clock is not known); with its
  /// offset from UTC when the value has one.
  /// </summary>
  public static (DateTime Local, int? OffsetMinutes)? CameraMoment(FileCaptureTime captureTime)
  {
    ArgumentNullException.ThrowIfNull(captureTime);
    if (!captureTime.IsCameraMoment || captureTime.IsUtc || captureTime.SourceKey is "IFD0:ModifyDate" or "XMP-xmp:ModifyDate"
        || captureTime.Local is not { Length: >= 19 } local
        || !DateTime.TryParseExact(local[..19], "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var moment))
    {
      return null;
    }

    return (moment, captureTime.OffsetMinutes);
  }

  /// <summary>
  /// How a folder date compares with a camera time: <c>same</c> inside the folder's day, month or
  /// year; <c>adjacent</c> a day off within 3 hours of midnight (a zone or UTC-day filing);
  /// <c>later</c> when the folder is dated after the camera time, <c>earlier</c> before it.
  /// </summary>
  public static string DayClass(FolderDate folder, DateTime camera)
  {
    ArgumentNullException.ThrowIfNull(folder);
    var start = folder.Precision == NameDatePrecision.Datetime ? folder.Value.Date : folder.Value;
    var end = folder.Precision == NameDatePrecision.Datetime ? start.AddDays(1) : folder.End;
    if (camera >= start && camera < end)
    {
      return "same";
    }

    if ((camera >= start.AddDays(-1) && camera < start && camera >= start - MidnightMargin)
        || (camera >= end && camera < end + MidnightMargin))
    {
      return "adjacent";
    }

    return camera < start ? "later" : "earlier";
  }

  /// <summary>
  /// How a name time compares with a camera time: <c>exact</c> inside the layout's expected window;
  /// <c>zone</c> a whole number of quarter hours off (up to 14 hours); <c>lag</c> after it;
  /// <c>early</c> before it. A UTC name is compared with the camera's instant when its offset is
  /// known. A date-only name compares days.
  /// </summary>
  public static string NameClass(NameDate name, DateTime nameMoment, DateTime camera, int? cameraOffsetMinutes)
  {
    ArgumentNullException.ThrowIfNull(name);
    if (name.SourcePrecision != NameDatePrecision.Datetime)
    {
      var nameDay = nameMoment.Date;
      return nameDay == camera.Date ? "exact" : nameDay > camera.Date ? "lag" : "early";
    }

    var cameraClock = name.IsUtc && cameraOffsetMinutes is { } offset ? camera.AddMinutes(-offset) : camera;
    var residual = (nameMoment - cameraClock).TotalSeconds;
    if (residual >= name.Pattern.ResidualMin && residual <= name.Pattern.ResidualMax)
    {
      return "exact";
    }

    var quarters = Math.Round(residual / 900d);
    var rest = residual - (quarters * 900d);
    if (quarters != 0 && Math.Abs(quarters * 900d) <= 14 * 3600 && rest >= name.Pattern.ResidualMin && rest <= name.Pattern.ResidualMax)
    {
      return "zone";
    }

    return residual > name.Pattern.ResidualMax ? "lag" : "early";
  }

  /// <summary>
  /// How a leading time compares with the camera's time of day: <c>agree</c> within a second, also
  /// across midnight; <c>offset</c> a whole number of hours off (up to 14), with the hours; else
  /// <c>other</c>.
  /// </summary>
  public static (string Class, int? OffsetHours) TokenClass(TimeSpan nameTime, TimeSpan cameraTime)
  {
    if (CameraQuirks.NameTimeAgrees(cameraTime, nameTime))
    {
      return ("agree", null);
    }

    var delta = (nameTime - cameraTime).TotalSeconds;
    delta -= Math.Round(delta / 86400d) * 86400d;
    var hours = (int)Math.Round(delta / 3600d);
    var tolerance = CameraQuirks.NameTimeTolerance.TotalSeconds;
    return hours != 0 && Math.Abs(hours) <= 14 && Math.Abs(delta - (hours * 3600d)) <= tolerance
        ? ("offset", hours)
        : ("other", null);
  }

  /// <summary>The key of a group: its kind, source folder, folders and layout, hashed to a short fixed length.</summary>
  public static string UnitKey(string kind, string sourceFolderId, string path, string layout)
  {
    var text = string.Join('\u001f', kind, sourceFolderId, path, layout);
    return kind + ":" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 12));
  }

  private static string UnitLabel(FolderDate folder) =>
      folder.ContextPath.Length == 0 ? folder.Pattern.Id : $"{folder.Pattern.Id} under {folder.ContextPath}";

  private static string Provenance(PathTimeReading reading, string? dayClass, string? nameClass, string? tokenClass, FileCaptureTime captureTime)
  {
    using var stream = new MemoryStream();
    using (var writer = new Utf8JsonWriter(stream))
    {
      writer.WriteStartObject();
      writer.WriteNumber("catalog", PathDateCatalog.Version);
      writer.WriteString("chosen", captureTime.SourceKey);
      if (reading.Name is { } name)
      {
        writer.WriteStartObject("name");
        WritePattern(writer, name.Pattern);
        if (name.Variant is { } variant)
        {
          writer.WriteString("marker", variant);
        }

        writer.WriteString("use", reading.NameUse.ToString().ToLowerInvariant());
        if (reading.NameUse == NameUse.Bound && name.Moment is { } nameMoment)
        {
          writer.WriteString("onOrBefore", FilenameDateParser.Bound(nameMoment, name.IsUtc, name.SourcePrecision, name.Text, name.Source, "filename", FilenameDateParser.AdapterName, string.Empty).NormalizedValue);
        }

        if (reading.NameUnit is { } unit)
        {
          writer.WriteString("group", unit);
          WriteState(writer, reading.NameState, reading.NameState?.NameVerdict, same: "agreeing");
        }

        if (nameClass is not null)
        {
          writer.WriteString("residual", nameClass);
        }

        writer.WriteEndObject();
      }

      if (reading.Folder is { } folder)
      {
        writer.WriteStartObject("folder");
        WritePattern(writer, folder.Pattern);
        writer.WriteString("folders", folder.Raw);
        writer.WriteString("use", reading.FolderUse.ToString().ToLowerInvariant());
        if (reading.FolderUse == FolderUse.Bound)
        {
          writer.WriteString("onOrBefore", FilenameDateParser.Bound(folder.Value, false, folder.Precision, folder.Raw, folder.Source, "folder", FolderDateParser.AdapterName, string.Empty).NormalizedValue);
        }

        writer.WriteString("group", reading.FolderUnit);
        WriteState(writer, reading.FolderState, reading.FolderState?.DayVerdict, same: "sameDay");
        if (dayClass is not null)
        {
          writer.WriteString("residual", dayClass);
        }

        writer.WriteEndObject();
      }

      if (reading.Token is { } token)
      {
        writer.WriteStartObject("leadingTime");
        WritePattern(writer, PathDateCatalog.Get(reading.Folder?.Pattern.Id == "sd-viewer-date" ? "sd-viewer-time" : "leading-time"));
        writer.WriteString("number", token.Text);
        writer.WriteBoolean("time", token.Time is not null);
        writer.WriteString("decision", reading.TimeDecision);
        if (reading.Time is { } time)
        {
          writer.WriteNumber("certainty", time.Certainty);
          if (time.OffsetHours != 0)
          {
            writer.WriteNumber("offsetHours", time.OffsetHours);
          }
        }

        if (reading.Series is { } series)
        {
          writer.WriteNumber("shots", series.Shots);
        }

        if (reading.FolderState is { } state)
        {
          writer.WriteString("verdict", state.TokenVerdict);
          writer.WriteNumber("n", state.Counts.TokenCompared);
          writer.WriteNumber("agreeing", state.Counts.TokenAgree);
        }

        if (tokenClass is not null)
        {
          writer.WriteString("residual", tokenClass);
        }

        writer.WriteEndObject();
      }

      writer.WriteEndObject();
    }

    return Encoding.UTF8.GetString(stream.ToArray());
  }

  private static void WritePattern(Utf8JsonWriter writer, PathDatePattern pattern)
  {
    writer.WriteString("pattern", pattern.Id);
    writer.WriteString("clock", pattern.Clock);
    writer.WriteString("event", pattern.Event);
    writer.WriteString("prior", pattern.Prior);
  }

  private static void WriteState(Utf8JsonWriter writer, PathTimeUnit? state, string? verdict, string same)
  {
    writer.WriteString("verdict", verdict ?? PathTimeVerdicts.Unverified);
    writer.WriteNumber("n", state?.Counts.Compared ?? 0);
    writer.WriteNumber(same, state?.Counts.Same ?? 0);
  }

  /// <summary>Checks that know nothing: every group unverified, no series, no proven camera.</summary>
  private sealed class NoLookup : IPathTimeLookup
  {
    public static readonly NoLookup Instance = new();

    public PathTimeUnit Unit(string unitKey) => PathTimeUnit.None(unitKey);

    public SeriesCheck Series(string sourceFolderId, string folderKey, DateOnly? folderDay) => new(0, 0, SeriesCheck.Few);

    public bool CameraProven(string cameraKey) => false;
  }
}

/// <summary>
/// The member row of one resolved revision in its groups (<see cref="PathTimeStore"/>): the classes
/// its camera time falls in, the verdicts its resolution read, and the provenance of its path dates.
/// </summary>
public sealed record PathTimeMember(
    string RevisionId,
    string FileCopyId,
    string? FolderUnit,
    string? FolderLabel,
    string? DayClass,
    string? DayVerdict,
    string? Token,
    bool? TokenValid,
    string? TokenClass,
    int? TokenOffsetHours,
    string? TokenVerdict,
    string? NameUnit,
    string? NameLabel,
    string? NameClass,
    string? NameVerdict,
    int CatalogVersion,
    string Provenance);
