using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>The narrowing set and response header produced by evaluating a gallery <c>distance</c> filter.</summary>
internal sealed record EvaluatedDistanceFilter(OrdinalBitmap Matches, JsonObject Header);

/// <summary>
/// Evaluates the gallery distance filter: required copy-descriptor picture distance, plus optional capture-time
/// distance (moment comparison when both carry offsets, clock-time period comparison otherwise) and own-position
/// haversine distance (excluding inferred places).
/// </summary>
internal static class LibraryDistanceEvaluator
{
  public const string MissingCaptureTimeReason = "This photo has no capture time.";
  public const string MissingPositionReason = "This photo has no position.";
  public const string MissingIndexReason = "This library has no copy-detection descriptors.";

  /// <summary>The widest gap between two UTC offsets (-12:00 and +14:00), used to prefilter clock-time candidates.</summary>
  private static readonly TimeSpan MaxOffsetDifference = TimeSpan.FromHours(26);

  /// <summary>Span exceeding the entire 0001-9999 calendar range, preventing <see cref="TimeSpan.FromSeconds"/> overflow.</summary>
  private const long MaxCalendarSeconds = 315_576_000_000L;

  public static async Task<EvaluatedDistanceFilter> EvaluateAsync(
      string databasePath,
      LibraryView view,
      CopyDescriptorIndex? copyDescriptors,
      MapPointIndex? mapPoints,
      LibraryDistanceRequest request,
      CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(view);
    ArgumentNullException.ThrowIfNull(request);

    if (request.Picture is not { } pictureDistance)
    {
      throw new LibraryQueryValidationException("distance.picture", "picture is a distance from 0 to 2.");
    }

    if (copyDescriptors is null)
    {
      throw new LibraryQueryUnavailableException("distance_not_available", MissingIndexReason);
    }

    var resolvedId = ResolveActiveItemId(databasePath, request.MinnexItemId);
    var pictureResult = await copyDescriptors.WithinAsync(resolvedId, pictureDistance, cancellationToken).ConfigureAwait(false);
    if (!pictureResult.Available)
    {
      throw new LibraryQueryUnavailableException("distance_not_available", pictureResult.Reason!);
    }

    var pictureSet = OrdinalBitmap.FromUnsorted(pictureResult.Ordinals);
    var intersection = pictureSet;

    if (request.TimeSeconds is { } timeSeconds)
    {
      var timeSet = EvaluateTimeDistance(databasePath, view, resolvedId, pictureResult.Ordinals, timeSeconds, cancellationToken);
      intersection = OrdinalBitmap.And(intersection, timeSet);
    }

    if (request.PositionMetres is { } positionMetres)
    {
      var positionSet = EvaluatePositionDistance(databasePath, mapPoints, resolvedId, positionMetres);
      intersection = OrdinalBitmap.And(intersection, positionSet);
    }

    var header = new JsonObject
    {
      ["minnexItemId"] = resolvedId,
      ["picture"] = pictureDistance,
      ["timeSeconds"] = request.TimeSeconds,
      ["positionMetres"] = request.PositionMetres,
      ["matches"] = intersection.Cardinality,
    };

    return new EvaluatedDistanceFilter(intersection, header);
  }

  private static string ResolveActiveItemId(string databasePath, string minnexItemId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var resolved = MinnexItems.ResolveId(connection, minnexItemId);
    if (resolved is null)
    {
      throw new LibraryQueryValidationException("distance.minnexItemId", $"Minnex item '{minnexItemId}' was not found.");
    }

    using var command = connection.CreateCommand();
    command.CommandText = "SELECT state FROM minnex_items WHERE id = $id;";
    command.Parameters.AddWithValue("$id", resolved);
    if (command.ExecuteScalar() is not string state || state != "active")
    {
      throw new LibraryQueryValidationException("distance.minnexItemId", $"Minnex item '{minnexItemId}' was not found.");
    }

    return resolved;
  }

  private static OrdinalBitmap EvaluatePositionDistance(
      string databasePath,
      MapPointIndex? mapPoints,
      string resolvedId,
      double metres)
  {
    if (mapPoints is null)
    {
      throw new LibraryQueryUnavailableException("map_not_available", "This library has no map of its photos, so a map box cannot narrow it.");
    }

    double latitude;
    double longitude;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      using var command = connection.CreateCommand();
      command.CommandText = """
          SELECT latitude, longitude
          FROM item_places
          WHERE minnex_item_id = $id AND own_position = 1 AND context_only = 0;
          """;
      command.Parameters.AddWithValue("$id", resolvedId);
      using var reader = command.ExecuteReader();
      if (!reader.Read() || reader.IsDBNull(0) || reader.IsDBNull(1))
      {
        throw new LibraryQueryUnavailableException("distance_not_available", MissingPositionReason);
      }

      latitude = reader.GetDouble(0);
      longitude = reader.GetDouble(1);
    }

    var ordinals = mapPoints.Current().OrdinalsWithin(latitude, longitude, metres);
    return OrdinalBitmap.FromUnsorted(ordinals);
  }

  private static OrdinalBitmap EvaluateTimeDistance(
      string databasePath,
      LibraryView view,
      string resolvedId,
      int[] candidateOrdinals,
      long timeSeconds,
      CancellationToken cancellationToken)
  {
    CapturePeriod selected;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      var records = LibraryItemRecords.ReadIds(connection, new[] { resolvedId });
      if (records.Count == 0)
      {
        throw new LibraryQueryValidationException("distance.minnexItemId", $"Minnex item '{resolvedId}' was not found.");
      }

      var record = records[0];
      var capture = record.Capture;
      if (capture.Precision == CapturePrecisionCodes.Unknown || capture.SortKey == CaptureSortKey.Undated)
      {
        throw new LibraryQueryUnavailableException("distance_not_available", MissingCaptureTimeReason);
      }

      TimeSpan? selectedOffset = null;
      if (capture.Precision == CapturePrecisionCodes.Datetime)
      {
        selectedOffset = ReadOwnOffset(connection, resolvedId);
      }

      selected = CapturePeriod.From(capture.SortKey, capture.Precision, selectedOffset);
    }

    var limit = TimeSpan.FromSeconds(Math.Min(timeSeconds, MaxCalendarSeconds));
    var prefilterLimit = selected.HasOffset ? limit + MaxOffsetDifference : limit;
    var immediateMatches = new List<int>();
    var offsetCandidates = selected.HasOffset ? new List<(int Ordinal, CapturePeriod Period)>() : null;

    var rows = view.Rows.Snapshot;
    using (view.Index.EnterRead())
    {
      var sortKeys = view.Index.SortKeys;
      var activeItems = view.Index.Items;
      foreach (var ordinal in candidateOrdinals)
      {
        cancellationToken.ThrowIfCancellationRequested();
        if ((uint)ordinal >= (uint)sortKeys.Length || !activeItems.Contains(ordinal))
        {
          continue;
        }

        var key = sortKeys[ordinal];
        if (key == CaptureSortKey.Undated)
        {
          continue;
        }

        var precision = (uint)ordinal < (uint)rows.Length ? rows[ordinal].Precision : CapturePrecisionCodes.Unknown;
        if (precision == CapturePrecisionCodes.Unknown)
        {
          continue;
        }

        var period = CapturePeriod.From(key, precision, offset: null);
        var clockGap = selected.ClockGapTo(period);
        if (clockGap > prefilterLimit)
        {
          continue;
        }

        if (offsetCandidates is not null && period.IsPoint)
        {
          offsetCandidates.Add((ordinal, period));
        }
        else if (clockGap <= limit)
        {
          immediateMatches.Add(ordinal);
        }
      }
    }

    if (offsetCandidates is { Count: > 0 })
    {
      using var connection = PipelineSqlite.OpenRead(databasePath);
      var offsetsByOrdinal = ReadOwnOffsetsByOrdinal(connection, offsetCandidates.Select(candidate => candidate.Ordinal).ToArray());
      foreach (var (ordinal, period) in offsetCandidates)
      {
        cancellationToken.ThrowIfCancellationRequested();
        var withOffset = offsetsByOrdinal.TryGetValue(ordinal, out var offset)
            ? period.WithOffset(offset)
            : period;
        if (selected.DistanceTo(withOffset) <= limit)
        {
          immediateMatches.Add(ordinal);
        }
      }
    }

    return OrdinalBitmap.FromUnsorted(immediateMatches);
  }

  /// <summary>
  /// Reads <c>minnex_items.captured_at_timezone</c> only when the item's effective capture time comes from its own
  /// held value (no active user time intent and no time lent by a look-alike).
  /// </summary>
  private static TimeSpan? ReadOwnOffset(SqliteConnection connection, string minnexItemId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT m.captured_at_timezone
        FROM minnex_items AS m
        LEFT JOIN item_capture_time_intent AS time ON time.minnex_item_id = m.id AND {OwnEvidence.TimeApplies("time", "m.id")}
        WHERE m.id = $id
          AND time.minnex_item_id IS NULL
          AND NOT EXISTS (
              SELECT 1 FROM effective_values AS lent
              WHERE lent.minnex_item_id = m.id
                AND lent.captured_at_source = 'copy'
                AND lent.captured_at_local IS NOT NULL
          );
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    return command.ExecuteScalar() is string timezone ? ParseOffset(timezone) : null;
  }

  private static Dictionary<int, TimeSpan> ReadOwnOffsetsByOrdinal(SqliteConnection connection, IReadOnlyList<int> ordinals)
  {
    var offsets = new Dictionary<int, TimeSpan>();
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT m.ordinal, m.captured_at_timezone
        FROM json_each($ordinals) AS wanted
        JOIN minnex_items AS m ON m.ordinal = wanted.value
        LEFT JOIN item_capture_time_intent AS time ON time.minnex_item_id = m.id AND {OwnEvidence.TimeApplies("time", "m.id")}
        WHERE m.captured_at_timezone IS NOT NULL
          AND time.minnex_item_id IS NULL
          AND NOT EXISTS (
              SELECT 1 FROM effective_values AS lent
              WHERE lent.minnex_item_id = m.id
                AND lent.captured_at_source = 'copy'
                AND lent.captured_at_local IS NOT NULL
          );
        """;
    var parameter = command.Parameters.Add("$ordinals", SqliteType.Text);
    foreach (var chunk in ordinals.Chunk(2_000))
    {
      parameter.Value = JsonSerializer.Serialize(chunk);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        if (!reader.IsDBNull(1) && ParseOffset(reader.GetString(1)) is { } offset)
        {
          offsets[reader.GetInt32(0)] = offset;
        }
      }
    }

    return offsets;
  }

  internal static TimeSpan? ParseOffset(string? timezone)
  {
    if (string.IsNullOrWhiteSpace(timezone))
    {
      return null;
    }

    var trimmed = timezone.Trim();
    if (trimmed.Equals("UTC", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("Z", StringComparison.OrdinalIgnoreCase))
    {
      return TimeSpan.Zero;
    }

    if (trimmed.Length is 6 or 5 && trimmed[0] is '+' or '-')
    {
      var sign = trimmed[0] == '-' ? -1 : 1;
      var hoursSpan = trimmed.AsSpan(1, 2);
      var minutesSpan = trimmed.Length == 6 && trimmed[3] == ':' ? trimmed.AsSpan(4, 2)
          : trimmed.Length == 5 ? trimmed.AsSpan(3, 2)
          : ReadOnlySpan<char>.Empty;
      if (minutesSpan.Length == 2
          && int.TryParse(hoursSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var hours)
          && int.TryParse(minutesSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)
          && hours <= 14
          && minutes < 60)
      {
        var span = new TimeSpan(hours, minutes, 0);
        return sign < 0 ? -span : span;
      }
    }

    return null;
  }

  /// <summary>
  /// The clock-time period covered by a capture time, plus its UTC instant when it is a datetime with a UTC offset.
  /// </summary>
  internal readonly record struct CapturePeriod(DateTime Start, DateTime End, DateTimeOffset? Instant, bool IsPoint)
  {
    public bool HasOffset => Instant.HasValue;

    public static CapturePeriod From(long sortKey, byte precision, TimeSpan? offset)
    {
      var day = CaptureSortKey.DayOf(sortKey);
      if (precision == CapturePrecisionCodes.Datetime && !CaptureSortKey.IsDateOnly(sortKey))
      {
        var ms = sortKey % CaptureSortKey.DaySpan;
        var clock = day.ToDateTime(TimeOnly.MinValue).AddMilliseconds(ms);
        DateTimeOffset? instant = offset is { } value ? new DateTimeOffset(clock, value) : null;
        return new CapturePeriod(clock, clock, instant, IsPoint: true);
      }

      if (precision == CapturePrecisionCodes.Date || (precision == CapturePrecisionCodes.Datetime && CaptureSortKey.IsDateOnly(sortKey)))
      {
        var start = day.ToDateTime(TimeOnly.MinValue);
        var end = day == DateOnly.MaxValue ? DateTime.MaxValue : day.AddDays(1).ToDateTime(TimeOnly.MinValue);
        return new CapturePeriod(start, end, null, IsPoint: false);
      }

      if (precision == CapturePrecisionCodes.Month)
      {
        var start = new DateTime(day.Year, day.Month, 1);
        var end = day.Year == 9999 && day.Month == 12 ? DateTime.MaxValue : start.AddMonths(1);
        return new CapturePeriod(start, end, null, IsPoint: false);
      }

      var yearStart = new DateTime(day.Year, 1, 1);
      var yearEnd = day.Year >= 9999 ? DateTime.MaxValue : new DateTime(day.Year + 1, 1, 1);
      return new CapturePeriod(yearStart, yearEnd, null, IsPoint: false);
    }

    public CapturePeriod WithOffset(TimeSpan offset) =>
        IsPoint ? new CapturePeriod(Start, End, new DateTimeOffset(Start, offset), IsPoint: true) : this;

    public TimeSpan ClockGapTo(CapturePeriod other)
    {
      if (End < other.Start)
      {
        return other.Start - End;
      }

      return other.End < Start ? Start - other.End : TimeSpan.Zero;
    }

    public TimeSpan DistanceTo(CapturePeriod other)
    {
      if (Instant is { } instant && other.Instant is { } otherInstant)
      {
        return (instant - otherInstant).Duration();
      }

      return ClockGapTo(other);
    }
  }
}
