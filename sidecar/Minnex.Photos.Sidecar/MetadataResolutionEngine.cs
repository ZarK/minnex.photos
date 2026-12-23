using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

public sealed record ResolutionRule(string Id, string FieldName, int Priority, string SourceCategory, string SourcePattern);

public sealed record ResolutionWarning(string FieldName, string WarningType, string Severity, string Message);

public sealed record ResolutionDecision(
        string FieldName,
        string? Value,
        string SelectedBy,
        RawMetadataFieldRow? SelectedCandidate,
        string? RuleId,
        int CandidateCount,
        bool HadConflicts,
        IReadOnlyList<ResolutionWarning> Warnings);

/// <summary>One candidate evaluated for a library field, with its validation, rule rank, selection and conflict status.</summary>
public sealed record EvaluatedMetadataCandidate(
        string FieldId,
        string? Value,
        string RawValue,
        string? Precision,
        string Source,
        string SourceCategory,
        string SourceFile,
        int? RulePriority,
        bool Valid,
        bool Selected,
        bool CountsAsConflict);

public sealed record MetadataResolutionResult(
        IReadOnlyDictionary<string, ResolutionDecision> Decisions,
        IReadOnlyList<ResolutionWarning> Warnings);

/// <summary>
/// Selects canonical metadata for one discovered file. This type receives only
/// the raw fields that belong to that file; duplicate grouping is not part of
/// metadata resolution.
/// </summary>
public sealed class MetadataResolutionEngine
{
  private const double MaximumAspectRatio = 100d;
  private const double GpsConflictDistanceMeters = 100d;
  private const double DurationConflictSeconds = 0.5d;
  private const double DurationConflictFraction = 0.01d;
  private static readonly TimeSpan TimestampConflictThreshold = TimeSpan.FromHours(24);

  /// <summary>
  /// Capture-date candidates that never count as a conflict: a copy's file times, and the dates a
  /// program last saved the file, disagree with the capture date on most photos; a GPS time can
  /// come from a stale fix, days or months before the photo.
  /// </summary>
  private const string FileTimeCategory = "filesystem";
  private static readonly HashSet<string> NonConflictingDateSources = new(StringComparer.Ordinal) { "IFD0:ModifyDate", "XMP-xmp:ModifyDate", "Composite:GPSDateTime" };

  /// <summary>The categories of dates read from a file name or a folder path rather than recorded in the file.</summary>
  private static readonly HashSet<string> NameDateCategories = new(StringComparer.OrdinalIgnoreCase) { "filename", "folder" };
  private static readonly Regex TrailingOffset = new(@"[+-]\d{2}:\d{2}$", RegexOptions.CultureInvariant);
  private static readonly DateTimeOffset DigitalMediaThreshold = new(1990, 1, 1, 0, 0, 0, TimeSpan.Zero);

  /// <summary>The first year a date read from a path may name: the first photographs.</summary>
  private const int FirstPathYear = 1826;

  /// <summary>
  /// Camera times a model writes on every photo, whatever the day: a clock the firmware never
  /// sets. They count as no camera time for that model only.
  /// </summary>
  private static readonly (string Model, string Value)[] ModelSentinels =
  {
    ("GT360", "2008-03-18T04:02:12"),
  };

  /// <summary>
  /// The resolution core: the decisions that count toward an item's conflicts and empty fields.
  /// </summary>
  private static readonly string[] CoreFields =
  {
        "captured_at", "latitude", "longitude", "altitude", "camera_make", "camera_model", "lens_model",
        "width", "height", "dimensions", "mime_type", "media_type", "orientation", "duration_seconds", "title", "description",
        "keywords", "display_name",
  };

  /// <summary>
  /// Camera settings that resolve like any other field but never raise a conflict and never count
  /// as an empty field: a video, a PNG or a scan has none, and that is not a data problem.
  /// </summary>
  private static readonly string[] PassThroughFieldNames = { "aperture", "exposure_time", "iso", "focal_length", "flash_fired" };

  private static readonly string[] CanonicalFields = CoreFields.Concat(PassThroughFieldNames).ToArray();
  private static readonly HashSet<string> PassThroughFieldSet = new(PassThroughFieldNames, StringComparer.Ordinal);

  private static readonly IReadOnlyDictionary<string, string> CanonicalFieldNames =
          new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
          {
            ["timestamp"] = "captured_at",
            ["captured_at"] = "captured_at",
            ["image_width"] = "width",
            ["width"] = "width",
            ["image_height"] = "height",
            ["height"] = "height",
            ["duration"] = "duration_seconds",
            ["duration_seconds"] = "duration_seconds",
            ["file_type"] = "media_type",
            ["mime_type"] = "mime_type",
          };

  private readonly Func<DateTimeOffset> utcNow;

  public MetadataResolutionEngine(Func<DateTimeOffset>? utcNow = null)
  {
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
  }

  /// <summary>The library fields that resolve decides for every item, in name order.</summary>
  public static IReadOnlyList<string> LibraryFields { get; } = CanonicalFields.Order(StringComparer.Ordinal).ToArray();

  /// <summary>True for a camera setting that never raises a conflict and never counts as an empty field.</summary>
  public static bool IsPassThroughField(string fieldName) => PassThroughFieldSet.Contains(fieldName);

  /// <summary>The library field that a candidate name feeds, or null when it feeds none.</summary>
  public static string? LibraryFieldOf(string normalizedName) => CanonicalField(normalizedName);

  public MetadataResolutionResult Resolve(IReadOnlyList<RawMetadataFieldRow> rawFields, IReadOnlyList<ResolutionRule> rules)
  {
    ArgumentNullException.ThrowIfNull(rawFields);
    ArgumentNullException.ThrowIfNull(rules);

    var candidatesByField = rawFields
            .Select(field => (Field: CanonicalField(field.NormalizedName), Candidate: field))
            .Where(mapped => mapped.Field is not null)
            .GroupBy(mapped => mapped.Field!, StringComparer.Ordinal)
            .ToDictionary(
                    group => group.Key,
                    group => group.Select(item => item.Candidate).OrderBy(field => field.FieldIndex).ToArray(),
                    StringComparer.Ordinal);
    var decisions = new Dictionary<string, ResolutionDecision>(StringComparer.Ordinal);
    var warnings = new List<ResolutionWarning>();
    foreach (var fieldName in CanonicalFields.Union(candidatesByField.Keys, StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal))
    {
      var candidates = candidatesByField.TryGetValue(fieldName, out var values) ? values : Array.Empty<RawMetadataFieldRow>();
      var validCandidates = FilterValid(fieldName, candidates, rawFields);
      var decisionWarnings = new List<ResolutionWarning>();
      DateTime? bound = null;
      if (fieldName == "captured_at" && CaptureBound(rawFields) is { } captureBound)
      {
        // The photo was taken on or before an import, upload or save: a file time after that is a copy time.
        bound = captureBound;
        var beforeBound = validCandidates.Where(candidate => !IsFileTime(candidate) || ClockOf(candidate) <= captureBound).ToList();
        if (beforeBound.Count < validCandidates.Count)
        {
          decisionWarnings.Add(new ResolutionWarning(fieldName, "capture_bound", "info", "File times after the time the photo was imported, uploaded or saved are copy times and are not used."));
        }

        validCandidates = beforeBound;
      }
      RawMetadataFieldRow? selected = null;
      ResolutionRule? selectedRule = null;
      if (validCandidates.Count == 0)
      {
        if (candidates.Length > 0)
        {
          decisionWarnings.Add(new ResolutionWarning(fieldName, "all_candidates_invalid", "warning", $"No valid {fieldName} value remains after validation."));
        }

        decisions[fieldName] = new ResolutionDecision(fieldName, null, "no_valid_candidates", null, null, candidates.Length, false, decisionWarnings);
        warnings.AddRange(decisionWarnings);
        continue;
      }

      foreach (var rule in rules.Where(rule => string.Equals(rule.FieldName, fieldName, StringComparison.Ordinal)).OrderBy(rule => rule.Priority).ThenBy(rule => rule.Id, StringComparer.Ordinal))
      {
        selected = validCandidates.FirstOrDefault(candidate => Matches(rule, candidate));
        if (selected is not null)
        {
          selectedRule = rule;
          break;
        }
      }

      if (fieldName == "captured_at" && selected is not null && CaptureDatePrecision.Of(selected) != NameDatePrecision.Datetime
              && (RecordedMoment(validCandidates, rules) ?? CaptureMomentWithin(selected, validCandidates, rules)) is { } moment)
      {
        (selected, selectedRule) = moment;
      }

      if (bound is not null && selected is not null && IsFileTime(selected))
      {
        // Under a bound, the earliest file time that is not after it is the best file time.
        selected = validCandidates.Where(IsFileTime).OrderBy(ClockOf).ThenBy(candidate => candidate.FieldIndex).First();
      }

      var selectedBy = selectedRule is null
              ? "confidence_fallback"
              : $"rule:{fieldName}:{selectedRule.SourceCategory}:{selectedRule.SourcePattern}";
      if (selected is null)
      {
        selected = validCandidates
                .OrderByDescending(candidate => candidate.ConfidenceHint ?? 0d)
                .ThenBy(candidate => candidate.FieldIndex)
                .First();
        decisionWarnings.Add(new ResolutionWarning(fieldName, "confidence_fallback", "info", $"No priority rule matched a valid {fieldName} value."));
      }

      var hasConflict = HasMeaningfulConflict(fieldName, validCandidates);
      if (hasConflict)
      {
        decisionWarnings.Add(new ResolutionWarning(fieldName, "metadata_conflict", "warning", $"Valid {fieldName} candidates disagree across sources."));
      }
      else if (bound is { } upper && !IsFileTime(selected) && !NameDateCategories.Contains(selected.SourceCategory) && CaptureSpan.Of(selected).Start > upper)
      {
        // The camera time wins, but a camera time after the import, upload or save of the photo is a disagreement to show.
        hasConflict = true;
        decisionWarnings.Add(new ResolutionWarning(fieldName, "metadata_conflict", "warning", "The camera time is later than the time the photo was imported, uploaded or saved."));
      }

      decisions[fieldName] = new ResolutionDecision(
              fieldName,
              fieldName switch
              {
                "keywords" => KeywordList(selected, validCandidates),
                "captured_at" => CaptureValue(selected),
                _ => selected.NormalizedValue,
              },
              selectedBy,
              selected,
              selectedRule?.Id,
              candidates.Length,
              hasConflict,
              decisionWarnings);
      warnings.AddRange(decisionWarnings);
    }

    if (HasGpsConflict(rawFields))
    {
      foreach (var fieldName in new[] { "latitude", "longitude" })
      {
        var decision = decisions[fieldName];
        if (decision.SelectedCandidate is null)
        {
          continue;
        }

        var conflictWarning = new ResolutionWarning(fieldName, "metadata_conflict", "warning", "Valid GPS candidates disagree across sources.");
        var decisionWarnings = decision.Warnings.Append(conflictWarning).ToArray();
        decisions[fieldName] = decision with { HadConflicts = true, Warnings = decisionWarnings };
        warnings.Add(conflictWarning);
      }
    }

    var width = decisions["width"];
    var height = decisions["height"];
    if (width.SelectedCandidate is not null && height.SelectedCandidate is not null)
    {
      decisions["dimensions"] = new ResolutionDecision(
              "dimensions",
              $"{width.Value}x{height.Value}",
              "derived:dimensions",
              null,
              null,
              width.CandidateCount + height.CandidateCount,
              width.HadConflicts || height.HadConflicts,
              Array.Empty<ResolutionWarning>());
    }

    return new MetadataResolutionResult(decisions, warnings);
  }

  /// <summary>
  /// Evaluates every candidate of one library field against the given rules, reporting validation,
  /// rule priority, selection, precision (for <c>captured_at</c>) and conflict participation.
  /// Results are ordered with the selected winner first, then valid candidates in rule-priority
  /// order, then invalid or unmatched candidates.
  /// </summary>
  public IReadOnlyList<EvaluatedMetadataCandidate> EvaluateCandidates(
          string fieldName,
          IReadOnlyList<RawMetadataFieldRow> rawFields,
          IReadOnlyList<ResolutionRule> rules,
          ResolutionDecision? resolvedDecision = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(fieldName);
    ArgumentNullException.ThrowIfNull(rawFields);
    ArgumentNullException.ThrowIfNull(rules);

    var candidates = rawFields
            .Where(field => string.Equals(CanonicalField(field.NormalizedName), fieldName, StringComparison.Ordinal))
            .OrderBy(field => field.FieldIndex)
            .ToArray();
    if (candidates.Length == 0)
    {
      return Array.Empty<EvaluatedMetadataCandidate>();
    }

    var decision = resolvedDecision ?? Resolve(rawFields, rules).Decisions.GetValueOrDefault(fieldName);
    var valid = FilterValid(fieldName, candidates, rawFields);
    if (fieldName == "captured_at" && CaptureBound(rawFields) is { } captureBound)
    {
      valid = valid.Where(candidate => !IsFileTime(candidate) || ClockOf(candidate) <= captureBound).ToList();
    }

    var validIndices = valid.Select(candidate => candidate.FieldIndex).ToHashSet();
    var fieldRules = rules
            .Where(rule => string.Equals(rule.FieldName, fieldName, StringComparison.Ordinal))
            .OrderBy(rule => rule.Priority)
            .ThenBy(rule => rule.Id, StringComparer.Ordinal)
            .ToArray();
    var selected = decision?.SelectedCandidate;

    return candidates
            .Select(candidate =>
            {
              var isValid = validIndices.Contains(candidate.FieldIndex);
              var isSelected = selected is not null
                      && candidate.FieldIndex == selected.FieldIndex
                      && string.Equals(candidate.FieldId, selected.FieldId, StringComparison.Ordinal);
              var matchedRule = fieldRules.FirstOrDefault(rule => Matches(rule, candidate));
              var precision = fieldName == "captured_at" ? CaptureDatePrecision.Of(candidate) : null;
              var value = fieldName == "captured_at" && isValid
                      ? CaptureValue(candidate)
                      : candidate.NormalizedValue;
              var countsAsConflict = isValid && !isSelected && selected is not null
                      && ConflictsWith(fieldName, candidate, rawFields, selected, rawFields, valid);
              return (
                  Order: (isSelected ? 0 : 1, isValid ? 0 : 1, matchedRule?.Priority ?? int.MaxValue, candidate.FieldIndex),
                  Candidate: new EvaluatedMetadataCandidate(
                      candidate.FieldId,
                      value,
                      candidate.RawValue,
                      precision,
                      candidate.Source,
                      candidate.SourceCategory,
                      candidate.SourceFile,
                      matchedRule?.Priority,
                      isValid,
                      isSelected,
                      countsAsConflict));
            })
            .OrderBy(item => item.Order)
            .Select(item => item.Candidate)
            .ToArray();
  }

  internal bool ConflictsWith(
          string fieldName,
          RawMetadataFieldRow candidate,
          IReadOnlyList<RawMetadataFieldRow> candidateFields,
          RawMetadataFieldRow selected,
          IReadOnlyList<RawMetadataFieldRow> selectedFields,
          IReadOnlyList<RawMetadataFieldRow>? sharedValidKeywords = null)
  {
    if (IsPassThroughField(fieldName))
    {
      return false;
    }

    if (fieldName == "captured_at")
    {
      return IsCaptureCandidate(candidate)
              && !NameDatePrecision.IsQualified(candidate.Source)
              && IsCaptureCandidate(selected)
              && !NameDatePrecision.IsQualified(selected.Source)
              && CaptureSpan.Of(candidate).DistanceTo(CaptureSpan.Of(selected)) > TimestampConflictThreshold;
    }

    if (fieldName == "keywords")
    {
      var candidateValid = sharedValidKeywords ?? FilterValid(fieldName, candidateFields.Where(f => CanonicalField(f.NormalizedName) == "keywords").ToArray(), candidateFields);
      var selectedValid = sharedValidKeywords ?? FilterValid(fieldName, selectedFields.Where(f => CanonicalField(f.NormalizedName) == "keywords").ToArray(), selectedFields);
      var candidateSet = string.Join('\u001f', KeywordSet(candidateValid, candidate.SourceFile, candidate.Source).Order(StringComparer.Ordinal));
      var selectedSet = string.Join('\u001f', KeywordSet(selectedValid, selected.SourceFile, selected.Source).Order(StringComparer.Ordinal));
      return !string.Equals(candidateSet, selectedSet, StringComparison.Ordinal);
    }

    if (fieldName is "latitude" or "longitude")
    {
      return TryGpsPoint(candidate, candidateFields, out var candidatePoint)
              && TryGpsPoint(selected, selectedFields, out var selectedPoint)
              && DistanceMeters(candidatePoint, selectedPoint) > GpsConflictDistanceMeters;
    }

    if (fieldName == "duration_seconds")
    {
      if (!TryFiniteNumber(candidate.NormalizedValue, out var candidateDuration)
          || !TryFiniteNumber(selected.NormalizedValue, out var selectedDuration))
      {
        return false;
      }

      var longest = Math.Max(candidateDuration, selectedDuration);
      return Math.Abs(candidateDuration - selectedDuration) > Math.Max(DurationConflictSeconds, longest * DurationConflictFraction);
    }

    return !string.Equals(candidate.NormalizedValue, selected.NormalizedValue, StringComparison.Ordinal);
  }

  private static bool TryGpsPoint(RawMetadataFieldRow candidate, IReadOnlyList<RawMetadataFieldRow> allFields, out (double Latitude, double Longitude) point)
  {
    point = default;
    var isLatitude = CanonicalField(candidate.NormalizedName) == "latitude";
    var otherName = isLatitude ? "longitude" : "latitude";
    var pair = allFields.FirstOrDefault(other => CanonicalField(other.NormalizedName) == otherName && IsPair(candidate, other));
    if (pair is null
        || !TryFiniteNumber(candidate.NormalizedValue, out var value)
        || !TryFiniteNumber(pair.NormalizedValue, out var pairedValue))
    {
      return false;
    }

    var latitude = isLatitude ? value : pairedValue;
    var longitude = isLatitude ? pairedValue : value;
    if (latitude is < -90d or > 90d || longitude is < -180d or > 180d || (latitude == 0d && longitude == 0d))
    {
      return false;
    }

    point = (latitude, longitude);
    return true;
  }

  private IReadOnlyList<RawMetadataFieldRow> FilterValid(string fieldName, IReadOnlyList<RawMetadataFieldRow> candidates, IReadOnlyList<RawMetadataFieldRow> allFields)
  {
    var valid = candidates.Where(candidate => IsCandidateValid(fieldName, candidate)).ToList();
    if (fieldName == "captured_at")
    {
      valid = valid.Where(candidate => !IsModelSentinel(candidate, allFields)).ToList();
    }
    else if (fieldName is "latitude" or "longitude")
    {
      valid = valid.Where(candidate => HasValidGpsPair(candidate, allFields)).ToList();
    }
    else if (fieldName is "width" or "height")
    {
      valid = valid.Where(candidate => HasValidDimensionPair(candidate, allFields)).ToList();
    }

    return valid;
  }

  private bool IsCandidateValid(string fieldName, RawMetadataFieldRow candidate) => fieldName switch
  {
    "captured_at" when NameDateCategories.Contains(candidate.SourceCategory) => IsValidPathTimestamp(candidate),
    "captured_at" => IsValidTimestamp(candidate.NormalizedValue),
    "latitude" or "longitude" or "altitude" => TryFiniteNumber(candidate.NormalizedValue, out _),
    "width" or "height" or "iso" => TryPositiveInteger(candidate.NormalizedValue, out _),
    "orientation" => TryPositiveInteger(candidate.NormalizedValue, out var orientation) && orientation is >= 1 and <= 8,
    "duration_seconds" => TryFiniteNumber(candidate.NormalizedValue, out var duration) && duration >= 0d,
    "aperture" or "exposure_time" or "focal_length" => TryFiniteNumber(candidate.NormalizedValue, out var setting) && setting > 0d,
    "flash_fired" => candidate.NormalizedValue is "0" or "1",
    _ => IsValidString(candidate.NormalizedValue),
  };

  private bool IsValidTimestamp(string? value)
  {
    if (string.IsNullOrWhiteSpace(value)
            || !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp))
    {
      return false;
    }

    var utcTimestamp = timestamp.ToUniversalTime();
    if (utcTimestamp == DateTimeOffset.UnixEpoch
            || utcTimestamp.Date is { Year: 2000, Month: 1, Day: 1 }
            || utcTimestamp.Date is { Year: 2001, Month: 1, Day: 1 }
            || utcTimestamp.Date is { Year: 2004, Month: 1, Day: 1 }
            || utcTimestamp < DigitalMediaThreshold)
    {
      return false;
    }

    return utcTimestamp <= utcNow().ToUniversalTime().AddYears(10);
  }

  /// <summary>
  /// A date read from a file name or a folder: any date from the first photographs on, and not in
  /// the far future. The reset-clock days of cameras (1 January 2000, 2001 and 2004) are camera
  /// facts and never make a folder or a name invalid. A name date the path checks refute is never
  /// chosen.
  /// </summary>
  private bool IsValidPathTimestamp(RawMetadataFieldRow candidate)
  {
    if (NameDatePrecision.IsRefuted(candidate.Source)
        || string.IsNullOrWhiteSpace(candidate.NormalizedValue)
        || !DateTimeOffset.TryParse(candidate.NormalizedValue, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp))
    {
      return false;
    }

    var utc = timestamp.ToUniversalTime();
    return utc.Year >= FirstPathYear && utc <= utcNow().ToUniversalTime().AddYears(10);
  }

  /// <summary>True when the candidate is the constant camera time its model writes on every photo.</summary>
  private static bool IsModelSentinel(RawMetadataFieldRow candidate, IReadOnlyList<RawMetadataFieldRow> allFields)
  {
    if (NameDateCategories.Contains(candidate.SourceCategory) || IsFileTime(candidate) || candidate.NormalizedValue is not { Length: >= 19 } value)
    {
      return false;
    }

    foreach (var (model, sentinel) in ModelSentinels)
    {
      if (string.CompareOrdinal(value, 0, sentinel, 0, 19) == 0
          && allFields.Any(field => field.NormalizedName == "camera_model" && string.Equals(field.NormalizedValue?.Trim(), model, StringComparison.OrdinalIgnoreCase)))
      {
        return true;
      }
    }

    return false;
  }

  /// <summary>
  /// The earliest upper bound of the capture time among the candidates (an import session, an upload
  /// or save time), as a clock time; null when there is none.
  /// </summary>
  private static DateTime? CaptureBound(IReadOnlyList<RawMetadataFieldRow> rawFields)
  {
    DateTime? earliest = null;
    foreach (var field in rawFields)
    {
      if (field.NormalizedName == FilenameDateParser.CaptureBoundName
          && field.NormalizedValue is { } value
          && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
          && (earliest is null || parsed.DateTime < earliest))
      {
        earliest = parsed.DateTime;
      }
    }

    return earliest;
  }

  private static bool IsFileTime(RawMetadataFieldRow candidate) => string.Equals(candidate.SourceCategory, FileTimeCategory, StringComparison.OrdinalIgnoreCase);

  /// <summary>The clock time of a capture candidate: a file time's UTC clock, or the clock time written in the value.</summary>
  private static DateTime ClockOf(RawMetadataFieldRow candidate) =>
      DateTimeOffset.Parse(candidate.NormalizedValue!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).DateTime;

  private static bool IsValidString(string? value)
  {
    if (string.IsNullOrWhiteSpace(value))
    {
      return false;
    }

    var trimmed = value.Trim();
    if (trimmed.Equals("n/a", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("unknown", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("<none>", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase))
    {
      return false;
    }

    return trimmed.Any(character => !char.IsControl(character));
  }

  private static bool HasValidGpsPair(RawMetadataFieldRow candidate, IReadOnlyList<RawMetadataFieldRow> allCandidates)
  {
    var otherName = CanonicalField(candidate.NormalizedName) == "latitude" ? "longitude" : "latitude";
    var pair = allCandidates.FirstOrDefault(other => CanonicalField(other.NormalizedName) == otherName && IsPair(candidate, other));
    if (pair is null || !TryFiniteNumber(candidate.NormalizedValue, out var coordinate) || !TryFiniteNumber(pair.NormalizedValue, out var pairedCoordinate))
    {
      return false;
    }

    var latitude = otherName == "latitude" ? pairedCoordinate : coordinate;
    var longitude = otherName == "longitude" ? pairedCoordinate : coordinate;
    return latitude is >= -90d and <= 90d
            && longitude is >= -180d and <= 180d
            && (latitude != 0d || longitude != 0d);
  }

  private static bool HasValidDimensionPair(RawMetadataFieldRow candidate, IReadOnlyList<RawMetadataFieldRow> allCandidates)
  {
    var otherName = CanonicalField(candidate.NormalizedName) == "width" ? "height" : "width";
    var pair = allCandidates.FirstOrDefault(other => CanonicalField(other.NormalizedName) == otherName && IsPair(candidate, other));
    if (pair is null || !TryPositiveInteger(candidate.NormalizedValue, out var dimension) || !TryPositiveInteger(pair.NormalizedValue, out var pairedDimension))
    {
      return false;
    }

    var width = otherName == "width" ? pairedDimension : dimension;
    var height = otherName == "height" ? pairedDimension : dimension;
    var ratio = (double)width / height;
    return ratio <= MaximumAspectRatio && ratio >= 1d / MaximumAspectRatio;
  }

  private static bool Matches(ResolutionRule rule, RawMetadataFieldRow candidate) =>
          string.Equals(rule.SourceCategory, candidate.SourceCategory, StringComparison.OrdinalIgnoreCase)
          && (rule.SourcePattern == "*" || string.Equals(rule.SourcePattern, candidate.Source, StringComparison.Ordinal));

  /// <summary>
  /// The keyword list of the winning source: the JSON array of every valid keyword with the same
  /// file and source as the winner, in candidate order, without repeats.
  /// </summary>
  private static string KeywordList(RawMetadataFieldRow selected, IReadOnlyList<RawMetadataFieldRow> candidates) =>
          JsonSerializer.Serialize(KeywordSet(candidates, selected.SourceFile, selected.Source));

  private static string[] KeywordSet(IReadOnlyList<RawMetadataFieldRow> candidates, string sourceFile, string source) =>
          candidates
                  .Where(candidate => string.Equals(candidate.SourceFile, sourceFile, StringComparison.Ordinal)
                          && string.Equals(candidate.Source, source, StringComparison.Ordinal))
                  .OrderBy(candidate => candidate.FieldIndex)
                  .Select(candidate => candidate.NormalizedValue!.Trim())
                  .Distinct(StringComparer.Ordinal)
                  .ToArray();

  private static bool HasMeaningfulConflict(string fieldName, IReadOnlyList<RawMetadataFieldRow> candidates)
  {
    if (candidates.Count < 2 || IsPassThroughField(fieldName))
    {
      return false;
    }

    if (fieldName == "keywords")
    {
      // Each file and source gives one keyword set; a conflict is another set, not another keyword.
      return candidates
              .Select(candidate => (candidate.SourceFile, candidate.Source))
              .Distinct()
              .Select(group => KeywordSet(candidates, group.SourceFile, group.Source).Order(StringComparer.Ordinal))
              .Select(set => string.Join('\u001f', set))
              .Distinct(StringComparer.Ordinal)
              .Skip(1)
              .Any();
    }

    if (fieldName == "captured_at")
    {
      // A folder date of a group that is not the capture day (album, mixed) never raises a conflict.
      var spans = candidates.Where(candidate => IsCaptureCandidate(candidate) && !NameDatePrecision.IsQualified(candidate.Source)).Select(CaptureSpan.Of).ToArray();
      return spans.Any(first => spans.Any(second => first.DistanceTo(second) > TimestampConflictThreshold));
    }

    if (fieldName is "latitude" or "longitude")
    {
      return false;
    }

    if (fieldName == "duration_seconds")
    {
      // Tools round a duration differently; only a difference of half a second and 1 % is a conflict.
      var durations = candidates.Select(candidate => double.Parse(candidate.NormalizedValue!, NumberStyles.Float, CultureInfo.InvariantCulture)).ToArray();
      var longest = durations.Max();
      return longest - durations.Min() > Math.Max(DurationConflictSeconds, longest * DurationConflictFraction);
    }

    return candidates.Select(candidate => candidate.NormalizedValue).Distinct(StringComparer.Ordinal).Skip(1).Any();
  }

  /// <summary>
  /// A capture-date candidate that counts as a capture: not a file time, a modify date or a GPS time.
  /// </summary>
  private static bool IsCaptureCandidate(RawMetadataFieldRow candidate) =>
          !string.Equals(candidate.SourceCategory, FileTimeCategory, StringComparison.OrdinalIgnoreCase)
          && !NonConflictingDateSources.Contains(candidate.Source);

  /// <summary>
  /// A capture date without a time, such as a date-only XMP-photoshop:DateCreated or a stand-in
  /// time, never outranks a time the file recorded: the first capture candidate in rule order that
  /// is a real moment from the file's own metadata or its sidecars (not a file name, a folder, an
  /// unchanged Apple Photos fallback, a file time, a modify date or a GPS time), and its rule;
  /// null when there is none.
  /// </summary>
  private static (RawMetadataFieldRow Candidate, ResolutionRule Rule)? RecordedMoment(
          IReadOnlyList<RawMetadataFieldRow> candidates,
          IReadOnlyList<ResolutionRule> rules)
  {
    foreach (var rule in rules.Where(rule => rule.FieldName == "captured_at").OrderBy(rule => rule.Priority).ThenBy(rule => rule.Id, StringComparer.Ordinal))
    {
      var moment = candidates.FirstOrDefault(candidate => Matches(rule, candidate)
              && IsCaptureCandidate(candidate)
              && !NameDateCategories.Contains(candidate.SourceCategory)
              && !IsUnchangedOsxPhotos(candidate)
              && CaptureDatePrecision.Of(candidate) == NameDatePrecision.Datetime);
      if (moment is not null)
      {
        return (moment, rule);
      }
    }

    return null;
  }

  private static bool IsUnchangedOsxPhotos(RawMetadataFieldRow candidate) =>
          string.Equals(candidate.SourceCategory, OsxPhotosJson.SourceCategory, StringComparison.OrdinalIgnoreCase)
          && !string.Equals(candidate.Source, "osxphotos:date_changed", StringComparison.Ordinal);

  /// <summary>
  /// The stored capture value of the winner: its normalized value, or for a winner of precision
  /// <c>date</c> the day alone at 00:00:00, so a stand-in time of day is never stored.
  /// </summary>
  private static string? CaptureValue(RawMetadataFieldRow selected)
  {
    var value = selected.NormalizedValue;
    if (value is null || CaptureDatePrecision.Of(selected) != NameDatePrecision.Date || value.Length < 10)
    {
      return value;
    }

    return string.Concat(value.AsSpan(0, 10), "T00:00:00");
  }

  /// <summary>
  /// For a capture date without a time and without a recorded moment, the first capture candidate
  /// in rule order with a time inside that day (or month or year), such as a file-name time, and
  /// its rule; null when there is none. The day stays the capture date, and the time only makes it
  /// precise.
  /// </summary>
  private static (RawMetadataFieldRow Candidate, ResolutionRule Rule)? CaptureMomentWithin(
          RawMetadataFieldRow period,
          IReadOnlyList<RawMetadataFieldRow> candidates,
          IReadOnlyList<ResolutionRule> rules)
  {
    var span = CaptureSpan.Of(period);
    foreach (var rule in rules.Where(rule => rule.FieldName == "captured_at").OrderBy(rule => rule.Priority).ThenBy(rule => rule.Id, StringComparer.Ordinal))
    {
      var moment = candidates.FirstOrDefault(candidate => Matches(rule, candidate)
              && IsCaptureCandidate(candidate)
              && CaptureDatePrecision.Of(candidate) == NameDatePrecision.Datetime
              && span.Contains(CaptureSpan.Of(candidate).Start));
      if (moment is not null)
      {
        return (moment, rule);
      }
    }

    return null;
  }

  /// <summary>
  /// The time a capture-date candidate covers, as the clock time written in the value: one moment,
  /// or a whole day, month or year for a value without a time. <c>Instant</c> is the moment of a
  /// value with an offset.
  /// </summary>
  private readonly record struct CaptureSpan(DateTime Start, DateTime End, DateTimeOffset? Instant)
  {
    public static CaptureSpan Of(RawMetadataFieldRow candidate)
    {
      var value = candidate.NormalizedValue!;
      var parsed = DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
      var clock = parsed.DateTime;
      return CaptureDatePrecision.Of(candidate) switch
      {
        NameDatePrecision.Date => new(clock.Date, clock.Date.AddDays(1), null),
        NameDatePrecision.Month => new(new DateTime(clock.Year, clock.Month, 1), new DateTime(clock.Year, clock.Month, 1).AddMonths(1), null),
        NameDatePrecision.Year => new(new DateTime(clock.Year, 1, 1), new DateTime(clock.Year + 1, 1, 1), null),
        _ => new(clock, clock, HasOffset(value) ? parsed : null),
      };
    }

    public bool Contains(DateTime clock) => clock >= Start && clock < End;

    /// <summary>
    /// How far apart two capture dates are: between two moments with offsets, the time between
    /// them; otherwise the gap between their clock times, which is zero when a day, month or year
    /// holds the other date. A value without an offset is never read as UTC.
    /// </summary>
    public TimeSpan DistanceTo(CaptureSpan other)
    {
      if (Instant is { } instant && other.Instant is { } otherInstant)
      {
        return (instant - otherInstant).Duration();
      }

      if (End < other.Start)
      {
        return other.Start - End;
      }

      return other.End < Start ? Start - other.End : TimeSpan.Zero;
    }

    private static bool HasOffset(string value) =>
            value.EndsWith('Z') || value.EndsWith('z') || TrailingOffset.IsMatch(value);
  }

  public static bool HasGpsConflict(IReadOnlyList<RawMetadataFieldRow> fields)
  {
    var latitudes = fields.Where(field => CanonicalField(field.NormalizedName) == "latitude").ToArray();
    var longitudes = fields.Where(field => CanonicalField(field.NormalizedName) == "longitude").ToArray();
    var points = (from latitude in latitudes
                  from longitude in longitudes
                  where IsValidGpsPair(latitude, longitude)
                  select (Latitude: double.Parse(latitude.NormalizedValue!, CultureInfo.InvariantCulture), Longitude: double.Parse(longitude.NormalizedValue!, CultureInfo.InvariantCulture)))
            .ToArray();
    return points.Any(first => points.Any(second => DistanceMeters(first, second) > GpsConflictDistanceMeters));
  }

  private static double DistanceMeters((double Latitude, double Longitude) first, (double Latitude, double Longitude) second)
  {
    const double earthRadiusMeters = 6_371_000d;
    var latitudeDelta = DegreesToRadians(second.Latitude - first.Latitude);
    var longitudeDelta = DegreesToRadians(second.Longitude - first.Longitude);
    var sinLatitude = Math.Sin(latitudeDelta / 2d);
    var sinLongitude = Math.Sin(longitudeDelta / 2d);
    var value = sinLatitude * sinLatitude
            + Math.Cos(DegreesToRadians(first.Latitude)) * Math.Cos(DegreesToRadians(second.Latitude)) * sinLongitude * sinLongitude;
    return 2d * earthRadiusMeters * Math.Asin(Math.Min(1d, Math.Sqrt(value)));
  }

  private static double DegreesToRadians(double value) => value * Math.PI / 180d;
  private static bool IsValidGpsPair(RawMetadataFieldRow latitude, RawMetadataFieldRow longitude) =>
          IsPair(latitude, longitude)
          && TryFiniteNumber(latitude.NormalizedValue, out var latitudeValue)
          && TryFiniteNumber(longitude.NormalizedValue, out var longitudeValue)
          && latitudeValue is >= -90d and <= 90d
          && longitudeValue is >= -180d and <= 180d
          && (latitudeValue != 0d || longitudeValue != 0d);
  /// <summary>
  /// True when two candidates complete one width and height, or latitude and longitude, pair: the
  /// mapping names the partner source of each mapped source, so ExifIFD:ExifImageWidth never pairs
  /// with IFD0:ImageHeight. A source the mapping does not pair pairs within its source group.
  /// </summary>
  private static bool IsPair(RawMetadataFieldRow first, RawMetadataFieldRow second) =>
          SameSourceGroup(first, second)
          && (MetadataEvidenceMapper.PairedSource(first.Source) is not { } partner
                  || string.Equals(second.Source, partner, StringComparison.Ordinal));
  private static bool SameSourceGroup(RawMetadataFieldRow first, RawMetadataFieldRow second) =>
          string.Equals(first.SourceCategory, second.SourceCategory, StringComparison.OrdinalIgnoreCase)
          && string.Equals(first.SourceFile, second.SourceFile, StringComparison.Ordinal)
          && string.Equals(first.ExtractedByAdapter, second.ExtractedByAdapter, StringComparison.Ordinal);
  private static string? CanonicalField(string normalizedName) =>
          CanonicalFieldNames.TryGetValue(normalizedName, out var mapped) ? mapped : CanonicalFields.Contains(normalizedName, StringComparer.Ordinal) ? normalizedName : null;
  private static bool TryFiniteNumber(string? value, out double parsed) =>
          double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed) && double.IsFinite(parsed);
  private static bool TryPositiveInteger(string? value, out int parsed) =>
          int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) && parsed > 0;
}

public sealed class ResolutionRulesetRepository
{
  private readonly string databasePath;

  public ResolutionRulesetRepository(string databasePath) => this.databasePath = databasePath;

  public IReadOnlyList<ResolutionRule> GetRules()
  {
    using var connection = OpenConnection();
    return GetRules(connection);
  }

  internal SqliteConnection OpenConnection() => PipelineSqlite.Open(databasePath, LibraryConnectionMode.Read, string.Empty);

  /// <summary>Reads the ruleset on an open connection, so a caller can read it once and reuse it.</summary>
  public static IReadOnlyList<ResolutionRule> GetRules(SqliteConnection connection)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT id, field_name, priority, source_category, source_pattern FROM resolution_rulesets ORDER BY field_name, priority, id;";
    using var reader = command.ExecuteReader();
    var rules = new List<ResolutionRule>();
    while (reader.Read())
    {
      rules.Add(new ResolutionRule(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3), reader.GetString(4)));
    }

    return rules;
  }
}
