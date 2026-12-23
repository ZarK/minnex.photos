using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// What copy detection, fusion and bursts read of one file copy's active revision: its capture
/// profile, the frame signals its camera recorded and the capture time it states.
/// </summary>
internal sealed record FileCopyCapture(CaptureProfile Profile, FrameSignals Signals, FileCaptureTime Time);

/// <summary>
/// Reads the capture profile, frame signals and capture time of revisions. The capture stages
/// derive them per revision from the stored evidence; an implementation reads what they stored.
/// </summary>
internal interface IFileCopyCaptureSource
{
  /// <summary>The capture facts of the given revisions, keyed by revision id; a revision without evidence is left out.</summary>
  IReadOnlyDictionary<string, FileCopyCapture> Read(SqliteConnection connection, IReadOnlyCollection<string> revisionIds, CancellationToken cancellationToken);
}

/// <summary>
/// Derives the capture facts of revisions from their stored evidence and resolution, the way the
/// capture profile stage does: the evidence is mapped and resolved again in memory, then
/// classified. No tool runs and nothing reads a file.
/// </summary>
internal sealed class EvidenceFileCopyCaptureSource : IFileCopyCaptureSource
{
  private readonly MetadataResolutionEngine resolutionEngine = new();

  public IReadOnlyDictionary<string, FileCopyCapture> Read(SqliteConnection connection, IReadOnlyCollection<string> revisionIds, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(revisionIds);
    var captures = new Dictionary<string, FileCopyCapture>(StringComparer.Ordinal);
    if (revisionIds.Count == 0)
    {
      return captures;
    }

    var files = new List<DiscoveredFileRow>(revisionIds.Count);
    foreach (var revisionId in revisionIds.Distinct(StringComparer.Ordinal))
    {
      if (ImportDiscoveryRepository.ReadRevision(connection, revisionId) is { } file)
      {
        files.Add(file);
      }
    }

    var inputs = ResolutionFieldBatchReader.Read(connection, files);
    var documents = MetadataEvidenceStore.ReadMany(connection, inputs.Keys);
    var rules = ResolutionRulesetRepository.GetRules(connection);
    foreach (var file in files)
    {
      cancellationToken.ThrowIfCancellationRequested();
      if (!inputs.TryGetValue(file.RevisionId, out var input) || !documents.TryGetValue(file.RevisionId, out var evidence))
      {
        continue;
      }

      var resolution = resolutionEngine.Resolve(input.Candidates, rules);
      var captureEvidence = CaptureEvidence.From(evidence.Document, file.RelativePath, resolution, file.FileFormat);
      var profile = CaptureProfiles.Classify(captureEvidence);
      var time = FileCaptureTimes.From(resolution.Decisions.GetValueOrDefault("captured_at"), file.RelativePath);
      var cameraFile = profile.Model is not null || profile.OriginKind == CaptureOrigins.Camera;
      var signals = FrameSignalReader.Read(captureEvidence.Exiftool, time, cameraFile, profile.Exposure);
      captures[file.RevisionId] = new FileCopyCapture(profile, signals, time);
    }

    return captures;
  }
}

/// <summary>
/// What copy detection read of the active revision of one file copy (<c>copy_file_facts</c>): the
/// facts copy detection, fusion and bursts compare, flattened from its capture facts.
/// </summary>
internal sealed record CopyFileFacts(
    string FileCopyId,
    string RevisionId,
    string MediaKind,
    string Format,
    int? Width,
    int? Height,
    string Origin,
    string? OriginApp,
    string SourceKey,
    string SourceKind,
    FileCaptureTime Time,
    FrameMoment? Moment,
    string? CounterModel,
    FrameCounters Counters,
    string? ContentId,
    string? BurstId,
    CaptureExposure? Exposure)
{
  public const string Photo = CaptureProfiles.PhotoKind;
  public const string Raw = CaptureProfiles.RawKind;
  public const string Video = CaptureProfiles.VideoKind;

  public bool IsVideo => MediaKind == Video;

  public bool IsRaw => MediaKind == Raw;

  /// <summary>Width × height after orientation; 0 when unknown.</summary>
  public long PixelArea => Width is > 0 && Height is > 0 ? (long)Width.Value * Height.Value : 0;

  /// <summary>
  /// The file's own capture time as text to the second, whatever its source, as resolution stores it,
  /// for the candidate rule of files that state the same second: a day without a time at midnight,
  /// a month or a year from a folder at its first day; null without a date.
  /// </summary>
  public string? CaptureSecond => Time.Local switch
  {
    null => null,
    { Length: >= 19 } local when Time.Precision == CapturePrecision.Datetime => local[..19],
    { Length: >= 10 } local when Time.Precision == CapturePrecision.Date => local[..10] + "T00:00:00",
    { Length: >= 7 } local when Time.Precision == CapturePrecision.Month => local[..7] + "-01T00:00:00",
    { Length: >= 4 } local when Time.Precision == CapturePrecision.Year => local[..4] + "-01-01T00:00:00",
    _ => null,
  };

  /// <summary>
  /// The capture time as copy detection compares it: the second as text, the fraction the file
  /// wrote, and whether the time is only a date or a guess (a stand-in, a file name, a folder or a
  /// file date).
  /// </summary>
  public CopyMoment? CopyMoment => CaptureSecond is { } second
      ? new CopyMoment(
          second,
          Time.Subsecond,
          Time.StandIn || Time.Precision != CapturePrecision.Datetime || Time.Source is CaptureTimeSource.FileName or CaptureTimeSource.Folder or CaptureTimeSource.FileDate)
      : null;

  public static CopyFileFacts From(string fileCopyId, string revisionId, FileCopyCapture capture)
  {
    ArgumentNullException.ThrowIfNull(capture);
    var profile = capture.Profile;
    var pixels = profile.Pixels is { Length: 2 } size && size[0] > 0 && size[1] > 0 ? size : null;
    return new CopyFileFacts(
        fileCopyId,
        revisionId,
        profile.FormatKind,
        profile.Format,
        pixels?[0],
        pixels?[1],
        profile.OriginKind,
        profile.OriginApp,
        profile.SourceKey,
        profile.SourceKind,
        capture.Time,
        capture.Signals.Moment,
        capture.Signals.Model,
        capture.Signals.Counters,
        capture.Signals.ContentId,
        capture.Signals.BurstId,
        capture.Signals.Exposure);
  }
}

/// <summary>Reads and writes <c>copy_file_facts</c>.</summary>
internal static class CopyFileFactsStore
{
  private const string Columns = """
      file_copy_id, revision_id, media_kind, format, width, height, origin, source_key, source_kind,
      captured_local, captured_offset, captured_utc, captured_precision, captured_source, captured_source_key,
      captured_stand_in, captured_subsecond, folder_month, moment_second, moment_fraction, counter_model,
      image_number, file_number, shutter_count, content_id, burst_id, f_number, exposure_seconds, iso, origin_app
      """;

  /// <summary>
  /// Forgets the facts of a file copy's revision when they hold another capture time than its resolution now gives,
  /// so the next copy sweep reads them again: a new mapping or rule can change the time of a file whose bytes stay.
  /// </summary>
  public static void ForgetIfTimeChanged(SqliteCommand command, string fileCopyId, string revisionId, FileCaptureTime time)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(time);
    command.Parameters.Clear();
    command.CommandText = """
        DELETE FROM copy_file_facts
        WHERE file_copy_id = $fileCopyId AND revision_id = $revisionId
          AND (captured_local IS NOT $local OR captured_precision IS NOT $precision OR captured_source_key IS NOT $sourceKey);
        """;
    command.Parameters.AddWithValue("$fileCopyId", fileCopyId);
    command.Parameters.AddWithValue("$revisionId", revisionId);
    command.Parameters.AddWithValue("$local", (object?)time.Local ?? DBNull.Value);
    command.Parameters.AddWithValue("$precision", time.Precision);
    command.Parameters.AddWithValue("$sourceKey", (object?)time.SourceKey ?? DBNull.Value);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  /// <summary>Writes the facts of file copies on the caller's command, replacing earlier ones.</summary>
  public static void Upsert(SqliteCommand command, IEnumerable<CopyFileFacts> facts, string now)
  {
    ArgumentNullException.ThrowIfNull(command);
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO copy_file_facts (
            file_copy_id, revision_id, media_kind, format, width, height, origin, source_key, source_kind,
            captured_local, captured_offset, captured_utc, captured_precision, captured_source, captured_source_key,
            captured_stand_in, captured_subsecond, folder_month, capture_second, moment_second, moment_fraction, counter_model,
            image_number, file_number, shutter_count, content_id, burst_id, f_number, exposure_seconds, iso, origin_app, read_at)
        VALUES (
            $fileCopyId, $revisionId, $mediaKind, $format, $width, $height, $origin, $sourceKey, $sourceKind,
            $capturedLocal, $capturedOffset, $capturedUtc, $capturedPrecision, $capturedSource, $capturedSourceKey,
            $capturedStandIn, $capturedSubsecond, $folderMonth, $captureSecond, $momentSecond, $momentFraction, $counterModel,
            $imageNumber, $fileNumber, $shutterCount, $contentId, $burstId, $fNumber, $exposureSeconds, $iso, $originApp, $now)
        ON CONFLICT (file_copy_id) DO UPDATE SET
            revision_id = excluded.revision_id, media_kind = excluded.media_kind, format = excluded.format,
            width = excluded.width, height = excluded.height, origin = excluded.origin, source_key = excluded.source_key,
            source_kind = excluded.source_kind,
            captured_local = excluded.captured_local, captured_offset = excluded.captured_offset, captured_utc = excluded.captured_utc,
            captured_precision = excluded.captured_precision, captured_source = excluded.captured_source,
            captured_source_key = excluded.captured_source_key, captured_stand_in = excluded.captured_stand_in,
            captured_subsecond = excluded.captured_subsecond, folder_month = excluded.folder_month,
            capture_second = excluded.capture_second, moment_second = excluded.moment_second, moment_fraction = excluded.moment_fraction,
            counter_model = excluded.counter_model, image_number = excluded.image_number, file_number = excluded.file_number,
            shutter_count = excluded.shutter_count, content_id = excluded.content_id, burst_id = excluded.burst_id,
            f_number = excluded.f_number, exposure_seconds = excluded.exposure_seconds, iso = excluded.iso,
            origin_app = excluded.origin_app, read_at = excluded.read_at,
            swept_revision_id = CASE WHEN copy_file_facts.revision_id = excluded.revision_id THEN copy_file_facts.swept_revision_id END;
        """;
    var parameters = new Dictionary<string, SqliteParameter>(StringComparer.Ordinal);
    foreach (var name in new[]
    {
      "$fileCopyId", "$revisionId", "$mediaKind", "$format", "$width", "$height", "$origin", "$sourceKey", "$sourceKind",
      "$capturedLocal", "$capturedOffset", "$capturedUtc", "$capturedPrecision", "$capturedSource", "$capturedSourceKey",
      "$capturedStandIn", "$capturedSubsecond", "$folderMonth", "$captureSecond", "$momentSecond", "$momentFraction", "$counterModel",
      "$imageNumber", "$fileNumber", "$shutterCount", "$contentId", "$burstId", "$fNumber", "$exposureSeconds", "$iso", "$originApp",
    })
    {
      // No declared type: each value binds as what it is, so numbers stay numbers.
      var parameter = command.CreateParameter();
      parameter.ParameterName = name;
      command.Parameters.Add(parameter);
      parameters[name] = parameter;
    }

    command.Parameters.AddWithValue("$now", now);
    foreach (var fact in facts)
    {
      parameters["$fileCopyId"].Value = fact.FileCopyId;
      parameters["$revisionId"].Value = fact.RevisionId;
      parameters["$mediaKind"].Value = fact.MediaKind;
      parameters["$format"].Value = fact.Format;
      parameters["$width"].Value = Db(fact.Width);
      parameters["$height"].Value = Db(fact.Height);
      parameters["$origin"].Value = fact.Origin;
      parameters["$sourceKey"].Value = fact.SourceKey;
      parameters["$sourceKind"].Value = fact.SourceKind;
      parameters["$capturedLocal"].Value = Db(fact.Time.Local);
      parameters["$capturedOffset"].Value = Db(fact.Time.OffsetMinutes);
      parameters["$capturedUtc"].Value = fact.Time.IsUtc ? 1 : 0;
      parameters["$capturedPrecision"].Value = fact.Time.Precision;
      parameters["$capturedSource"].Value = fact.Time.Source;
      parameters["$capturedSourceKey"].Value = Db(fact.Time.SourceKey);
      parameters["$capturedStandIn"].Value = fact.Time.StandIn ? 1 : 0;
      parameters["$capturedSubsecond"].Value = Db(fact.Time.Subsecond);
      parameters["$folderMonth"].Value = Db(fact.Time.FolderMonth);
      parameters["$captureSecond"].Value = Db(fact.CaptureSecond);
      parameters["$momentSecond"].Value = Db(fact.Moment?.Second);
      parameters["$momentFraction"].Value = Db(fact.Moment?.Fraction);
      parameters["$counterModel"].Value = Db(fact.CounterModel);
      parameters["$imageNumber"].Value = Db(fact.Counters.ImageNumber);
      parameters["$fileNumber"].Value = Db(fact.Counters.FileNumber);
      parameters["$shutterCount"].Value = Db(fact.Counters.ShutterCount);
      parameters["$contentId"].Value = Db(fact.ContentId);
      parameters["$burstId"].Value = Db(fact.BurstId);
      parameters["$fNumber"].Value = Db(fact.Exposure?.FNumber);
      parameters["$exposureSeconds"].Value = Db(fact.Exposure?.ExposureSeconds);
      parameters["$iso"].Value = Db(fact.Exposure?.Iso);
      parameters["$originApp"].Value = Db(fact.OriginApp);
      command.ExecuteNonQuery();
    }

    command.Parameters.Clear();
  }

  /// <summary>Records that copy detection swept a file copy at a revision. The file copy's facts row must exist.</summary>
  public static void MarkSwept(SqliteCommand command, IEnumerable<(string FileCopyId, string RevisionId)> swept)
  {
    ArgumentNullException.ThrowIfNull(command);
    command.Parameters.Clear();
    command.CommandText = "UPDATE copy_file_facts SET swept_revision_id = $revisionId WHERE file_copy_id = $fileCopyId AND revision_id = $revisionId;";
    var fileCopyId = command.Parameters.Add("$fileCopyId", SqliteType.Text);
    var revisionId = command.Parameters.Add("$revisionId", SqliteType.Text);
    foreach (var (id, revision) in swept)
    {
      fileCopyId.Value = id;
      revisionId.Value = revision;
      command.ExecuteNonQuery();
    }

    command.Parameters.Clear();
  }

  /// <summary>Clears the swept revision of a file copy so the next copy sweep evaluates it again without discarding its cached facts.</summary>
  public static void ClearSwept(SqliteCommand command, string fileCopyId)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentException.ThrowIfNullOrEmpty(fileCopyId);
    command.Parameters.Clear();
    command.CommandText = "UPDATE copy_file_facts SET swept_revision_id = NULL WHERE file_copy_id = $fileCopyId;";
    command.Parameters.AddWithValue("$fileCopyId", fileCopyId);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  /// <summary>The revision copy detection last swept each file copy at, keyed by file copy id; null for one not swept at its facts' revision.</summary>
  public static Dictionary<string, string?> ReadSwept(SqliteConnection connection, IEnumerable<string> fileCopyIds)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT file_copy_id, swept_revision_id FROM copy_file_facts WHERE file_copy_id IN (SELECT value FROM json_each($ids));";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(fileCopyIds.Distinct(StringComparer.Ordinal)));
    var swept = new Dictionary<string, string?>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      swept[reader.GetString(0)] = reader.IsDBNull(1) ? null : reader.GetString(1);
    }

    return swept;
  }

  /// <summary>The stored facts of file copies, keyed by file copy id.</summary>
  public static Dictionary<string, CopyFileFacts> Read(SqliteConnection connection, IEnumerable<string> fileCopyIds, SqliteTransaction? transaction = null)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = $"SELECT {Columns} FROM copy_file_facts WHERE file_copy_id IN (SELECT value FROM json_each($ids));";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(fileCopyIds.Distinct(StringComparer.Ordinal)));
    return ReadRows(command);
  }

  /// <summary>The file copies whose own capture time is one of the given seconds.</summary>
  public static Dictionary<string, CopyFileFacts> ReadByCaptureSecond(SqliteConnection connection, IEnumerable<string> seconds) =>
      ReadWhere(connection, "capture_second IN (SELECT value FROM json_each($values))", seconds);

  /// <summary>The file copies with one of the given content identifiers.</summary>
  public static Dictionary<string, CopyFileFacts> ReadByContentId(SqliteConnection connection, IEnumerable<string> contentIds) =>
      ReadWhere(connection, "content_id IN (SELECT value FROM json_each($values))", contentIds);

  /// <summary>The file copies whose camera recorded one of the given seconds.</summary>
  public static Dictionary<string, CopyFileFacts> ReadByMomentSecond(SqliteConnection connection, IEnumerable<string> seconds) =>
      ReadWhere(connection, "moment_second IN (SELECT value FROM json_each($values))", seconds);

  /// <summary>
  /// The file copies of the opposite still/RAW kind within one second of the given files' capture timestamps,
  /// so RAW+JPEG pairs within ±1 second are loaded for visual verification without loading unrelated same-kind files.
  /// </summary>
  public static IReadOnlyList<string> ReadRawPairPartners(SqliteConnection connection, IReadOnlyCollection<CopyFileFacts> dirtyFacts)
  {
    var rawSeconds = CollectExactSeconds(dirtyFacts.Where(fact => fact.IsRaw));
    var photoSeconds = CollectExactSeconds(dirtyFacts.Where(fact => fact.MediaKind == CopyFileFacts.Photo));
    if (rawSeconds.Length == 0 && photoSeconds.Length == 0)
    {
      return Array.Empty<string>();
    }

    var ids = new HashSet<string>(StringComparer.Ordinal);
    if (rawSeconds.Length > 0)
    {
      AddPartnersByAdjacentSeconds(connection, CopyFileFacts.Photo, rawSeconds, ids);
    }

    if (photoSeconds.Length > 0)
    {
      AddPartnersByAdjacentSeconds(connection, CopyFileFacts.Raw, photoSeconds, ids);
    }

    return ids.ToArray();
  }

  private static string[] CollectExactSeconds(IEnumerable<CopyFileFacts> facts)
  {
    var expanded = new HashSet<string>(StringComparer.Ordinal);
    foreach (var fact in facts)
    {
      AddAdjacent(expanded, fact.Moment?.Second);
      if (fact.Time.Precision == CapturePrecision.Datetime && !fact.Time.StandIn)
      {
        AddAdjacent(expanded, fact.CaptureSecond);
      }
    }

    return expanded.ToArray();
  }

  private static void AddAdjacent(HashSet<string> target, string? second)
  {
    if (second is null)
    {
      return;
    }

    if (DateTime.TryParseExact(second, "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value))
    {
      target.Add(value.AddSeconds(-1).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture));
      target.Add(second);
      target.Add(value.AddSeconds(1).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture));
    }
    else
    {
      target.Add(second);
    }
  }

  private static void AddPartnersByAdjacentSeconds(SqliteConnection connection, string targetMediaKind, string[] seconds, HashSet<string> ids)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT file_copy_id FROM copy_file_facts
        WHERE media_kind = $kind AND moment_second IN (SELECT value FROM json_each($seconds))
        UNION
        SELECT file_copy_id FROM copy_file_facts
        WHERE media_kind = $kind AND capture_second IN (SELECT value FROM json_each($seconds));
        """;
    command.Parameters.AddWithValue("$kind", targetMediaKind);
    command.Parameters.AddWithValue("$seconds", JsonSerializer.Serialize(seconds));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }
  }

  private static Dictionary<string, CopyFileFacts> ReadWhere(SqliteConnection connection, string condition, IEnumerable<string> values)
  {
    var list = values.Distinct(StringComparer.Ordinal).ToArray();
    if (list.Length == 0)
    {
      return new Dictionary<string, CopyFileFacts>(StringComparer.Ordinal);
    }

    using var command = connection.CreateCommand();
    command.CommandText = $"SELECT {Columns} FROM copy_file_facts WHERE {condition};";
    command.Parameters.AddWithValue("$values", JsonSerializer.Serialize(list));
    return ReadRows(command);
  }

  private static Dictionary<string, CopyFileFacts> ReadRows(SqliteCommand command)
  {
    var facts = new Dictionary<string, CopyFileFacts>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var time = new FileCaptureTime(
          Text(reader, 9),
          reader.IsDBNull(10) ? null : reader.GetInt32(10),
          reader.GetInt32(11) == 1,
          reader.GetString(12),
          reader.GetString(13),
          Text(reader, 14),
          reader.GetInt32(15) == 1,
          Text(reader, 16),
          Text(reader, 17));
      var momentSecond = Text(reader, 18);
      var fact = new CopyFileFacts(
          reader.GetString(0),
          reader.GetString(1),
          reader.GetString(2),
          reader.GetString(3),
          reader.IsDBNull(4) ? null : reader.GetInt32(4),
          reader.IsDBNull(5) ? null : reader.GetInt32(5),
          reader.GetString(6),
          Text(reader, 29),
          reader.GetString(7),
          reader.GetString(8),
          time,
          momentSecond is null ? null : new FrameMoment(momentSecond, Text(reader, 19)),
          Text(reader, 20),
          new FrameCounters(Text(reader, 21), Text(reader, 22), Text(reader, 23)),
          Text(reader, 24),
          Text(reader, 25),
          reader.IsDBNull(26) && reader.IsDBNull(27) && reader.IsDBNull(28)
              ? null
              : new CaptureExposure(
                  reader.IsDBNull(26) ? null : reader.GetDouble(26),
                  reader.IsDBNull(27) ? null : reader.GetDouble(27),
                  reader.IsDBNull(28) ? null : reader.GetInt32(28)));
      facts[fact.FileCopyId] = fact;
    }

    return facts;
  }

  private static string? Text(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

  private static object Db(string? value) => value is null ? DBNull.Value : value;

  private static object Db(int? value) => value is null ? DBNull.Value : value.Value;

  private static object Db(double? value) => value is null ? DBNull.Value : value.Value;

  /// <summary>The exposure time as the text copy detection compares ("0.008333"), the shortest form that reads back the same.</summary>
  public static string? ShutterText(double? seconds) => seconds?.ToString("R", CultureInfo.InvariantCulture);
}

/// <summary>
/// The five segments of a 64-bit dHash (13, 13, 13, 13 and 12 bits): two hashes at most 4 bits apart
/// differ in at most four segments, so they share at least one exactly. <see cref="DhashSegmentStore"/> indexes them.
/// </summary>
internal static class DhashSegments
{
  private static readonly (int Shift, int Bits)[] Segments = { (51, 13), (38, 13), (25, 13), (12, 13), (0, 12) };

  public static int Count => Segments.Length;

  public static int Value(long hash, int segment)
  {
    var (shift, bits) = Segments[segment];
    return (int)(((ulong)hash >> shift) & ((1UL << bits) - 1));
  }
}
