using System.Buffers.Binary;
using System.Globalization;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// Reads FIT activity files: the record messages (time, position in semicircles, altitude or enhanced altitude,
/// heart rate, distance), the session message (sport, sub-sport, start, total distance, elapsed time, energy,
/// total ascent and descent, average and maximum heart rate; the first value of each field wins), the file id
/// (the file's type, the maker, product and serial number of the recording device, and when it created the file)
/// and the activity message, whose local timestamp beside its UTC timestamp gives the workout's UTC offset.
/// Definition messages of either byte order, developer fields, compressed timestamp headers and chained files are
/// understood; CRC errors are ignored, as a broken checksum says nothing about the values.
/// </summary>
public static class FitReader
{
  private const int FileIdMessage = 0;
  private const int SessionMessage = 18;
  private const int RecordMessage = 20;
  private const int ActivityMessage = 34;
  private const int TimestampField = 253;
  private const long ActivityFileType = 4;

  /// <summary>FIT makers whose files are written by another app from a device's data, not by the device.</summary>
  private static readonly HashSet<long> ConverterMakers = [255, 265];

  /// <summary>The largest UTC offset a local timestamp may give, in minutes.</summary>
  private const int LargestOffsetMinutes = 14 * 60;
  private const uint FirstAbsoluteTime = 0x10000000;
  private static readonly DateTime FitEpoch = new(1989, 12, 31, 0, 0, 0, DateTimeKind.Utc);

  private static readonly Dictionary<long, string> Sports = new()
  {
    [0] = "generic", [1] = "running", [2] = "cycling", [3] = "transition", [4] = "fitness_equipment", [5] = "swimming", [6] = "basketball",
    [7] = "soccer", [8] = "tennis", [9] = "american_football", [10] = "training", [11] = "walking", [12] = "cross_country_skiing",
    [13] = "alpine_skiing", [14] = "snowboarding", [15] = "rowing", [16] = "mountaineering", [17] = "hiking", [18] = "multisport",
    [19] = "paddling", [20] = "flying", [21] = "e_biking", [22] = "motorcycling", [23] = "boating", [24] = "driving", [25] = "golf",
    [26] = "hang_gliding", [27] = "horseback_riding", [28] = "hunting", [29] = "fishing", [30] = "inline_skating", [31] = "rock_climbing",
    [32] = "sailing", [33] = "ice_skating", [34] = "sky_diving", [35] = "snowshoeing", [36] = "snowmobiling", [37] = "stand_up_paddleboarding",
    [38] = "surfing", [39] = "wakeboarding", [40] = "water_skiing", [41] = "kayaking", [42] = "rafting", [43] = "windsurfing", [44] = "kitesurfing",
    [45] = "tactical", [46] = "jumpmaster", [47] = "boxing", [48] = "floor_climbing", [49] = "baseball", [53] = "diving", [62] = "hiit",
    [64] = "racket", [65] = "wheelchair_push_walk", [66] = "wheelchair_push_run", [67] = "meditation", [69] = "disc_golf", [71] = "cricket",
    [72] = "rugby", [73] = "hockey", [74] = "lacrosse", [75] = "volleyball", [76] = "water_tubing", [77] = "wakesurfing",
    [80] = "mixed_martial_arts", [82] = "snorkeling", [83] = "dance", [84] = "jump_rope",
  };

  private static readonly Dictionary<long, string> SubSports = new()
  {
    [0] = "generic", [1] = "treadmill", [2] = "street", [3] = "trail", [4] = "track", [5] = "spin", [6] = "indoor_cycling", [7] = "road",
    [8] = "mountain", [9] = "downhill", [10] = "recumbent", [11] = "cyclocross", [12] = "hand_cycling", [13] = "track_cycling",
    [14] = "indoor_rowing", [15] = "elliptical", [16] = "stair_climbing", [17] = "lap_swimming", [18] = "open_water",
    [19] = "flexibility_training", [20] = "strength_training", [21] = "warm_up", [22] = "match", [23] = "exercise", [24] = "challenge",
    [25] = "indoor_skiing", [26] = "cardio_training", [27] = "indoor_walking", [28] = "e_bike_fitness", [29] = "bmx", [30] = "casual_walking",
    [31] = "speed_walking", [32] = "bike_to_run_transition", [33] = "run_to_bike_transition", [34] = "swim_to_bike_transition", [35] = "atv",
    [36] = "motocross", [37] = "backcountry", [38] = "resort", [39] = "rc_drone", [40] = "wingsuit", [41] = "whitewater", [42] = "skate_skiing",
    [43] = "yoga", [44] = "pilates", [45] = "indoor_running", [46] = "gravel_cycling", [47] = "e_bike_mountain", [48] = "commuting",
    [49] = "mixed_surface", [50] = "navigate", [51] = "track_me", [52] = "map", [53] = "single_gas_diving", [54] = "multi_gas_diving",
    [55] = "gauge_diving", [56] = "apnea_diving", [57] = "apnea_hunting", [58] = "virtual_activity", [59] = "obstacle", [62] = "breathing",
    [65] = "sail_race", [67] = "ultra", [68] = "indoor_climbing", [69] = "bouldering", [70] = "hiit", [73] = "amrap", [74] = "emom",
    [75] = "tabata", [84] = "pickleball", [85] = "padel", [86] = "indoor_wheelchair_walk", [87] = "indoor_wheelchair_run",
    [88] = "indoor_hand_cycling", [94] = "squash", [95] = "badminton", [96] = "racquetball", [97] = "table_tennis", [110] = "fly_canopy",
    [111] = "fly_paraglide", [112] = "fly_paramotor", [113] = "fly_pressurized", [114] = "fly_navigate", [115] = "fly_timer",
    [116] = "fly_altimeter", [117] = "fly_wx", [118] = "fly_vfr", [119] = "fly_ifr",
  };

  public static ParsedTrack Read(Stream stream)
  {
    ArgumentNullException.ThrowIfNull(stream);
    using var buffer = new MemoryStream();
    stream.CopyTo(buffer);
    return Read(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
  }

  public static ParsedTrack Read(ReadOnlySpan<byte> data)
  {
    var points = new List<TrackPoint>();
    var messages = new Messages();
    var position = 0;
    var files = 0;
    while (position + 12 <= data.Length)
    {
      var headerSize = data[position];
      if (headerSize is not (12 or 14) || position + headerSize > data.Length || !data.Slice(position + 8, 4).SequenceEqual(".FIT"u8))
      {
        break;
      }

      var dataSize = BinaryPrimitives.ReadUInt32LittleEndian(data[(position + 4)..]);
      var start = position + headerSize;
      var end = (int)Math.Min(data.Length, start + (long)dataSize);
      ReadRecords(data[start..end], points, messages);
      files++;
      position = end + 2;
    }

    if (files == 0)
    {
      throw new FormatException("The file is not a FIT file.");
    }

    var session = messages.Session;
    string? SessionText(int field, Dictionary<long, string> names) =>
        session.TryGetValue(field, out var value) ? names.GetValueOrDefault(value, value.ToString(CultureInfo.InvariantCulture)) : null;

    var totals = new TrackSessionTotals(
        session.TryGetValue(2, out var startTime) ? Time(startTime) : null,
        session.TryGetValue(9, out var distance) ? distance / 100.0 : null,
        session.TryGetValue(7, out var elapsed) ? elapsed / 1000.0 : null,
        session.TryGetValue(22, out var ascent) ? ascent : null,
        session.TryGetValue(16, out var average) ? (int)average : null,
        session.TryGetValue(17, out var maximum) ? (int)maximum : null,
        session.TryGetValue(11, out var calories) ? calories : null,
        session.TryGetValue(23, out var descent) ? descent : null);
    var sportText = $"{SessionText(5, Sports) ?? string.Empty} {SessionText(6, SubSports) ?? string.Empty}".Trim();
    var fileId = messages.FileId;
    var maker = fileId.TryGetValue(1, out var manufacturer) ? manufacturer : (long?)null;
    string? device = maker is { } makerId && fileId.TryGetValue(3, out var serial)
        ? string.Create(CultureInfo.InvariantCulture, $"fit:{makerId}:{serial}")
        : null;
    string? recording = fileId.TryGetValue(4, out var created) && Time(created) is { } createdUtc
        ? createdUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)
        : null;
    int? offset = null;
    if (messages.Activity.TryGetValue(TimestampField, out var activityTime) && messages.Activity.TryGetValue(5, out var localTime)
        && Time(activityTime) is not null && Math.Abs(localTime - activityTime) <= LargestOffsetMinutes * 60L)
    {
      offset = (int)Math.Round((localTime - activityTime) / 60.0);
    }

    return new ParsedTrack(TrackFormat.Fit, null, sportText.Length == 0 ? null : sportText, points, Session: totals)
    {
      Sport = WorkoutSports.FromFit(session.TryGetValue(5, out var sport) ? sport : null, session.TryGetValue(6, out var subSport) ? subSport : null),
      Origin = maker is { } made && !ConverterMakers.Contains(made) ? SourceOrigin.Device : SourceOrigin.Converted,
      RecordsActivity = !fileId.TryGetValue(0, out var type) || type == ActivityFileType,
      Identity = new TrackIdentity(
          device is not null && recording is not null ? [$"{device}:{recording}"] : [],
          device,
          recording,
          offset),
    };
  }

  private static void ReadRecords(ReadOnlySpan<byte> records, List<TrackPoint> points, Messages messages)
  {
    var definitions = new Definition?[16];
    uint lastTimestamp = 0;
    var offset = 0;
    while (offset < records.Length)
    {
      var header = records[offset++];
      if ((header & 0x80) != 0)
      {
        // Compressed timestamp: a 5-bit offset from the last full timestamp, rolling over every 32 s.
        var local = (header >> 5) & 0x03;
        var timeOffset = (uint)(header & 0x1F);
        var timestamp = (lastTimestamp & ~0x1Fu) + timeOffset;
        if (timeOffset < (lastTimestamp & 0x1F))
        {
          timestamp += 0x20;
        }

        lastTimestamp = timestamp;
        if (definitions[local] is not { } compressed || !ReadData(records, ref offset, compressed, timestamp, points, messages, ref lastTimestamp))
        {
          return;
        }

        continue;
      }

      var localType = header & 0x0F;
      if ((header & 0x40) != 0)
      {
        if (offset + 5 > records.Length)
        {
          return;
        }

        var bigEndian = records[offset + 1] == 1;
        var global = bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(records[(offset + 2)..]) : BinaryPrimitives.ReadUInt16LittleEndian(records[(offset + 2)..]);
        var count = records[offset + 4];
        offset += 5;
        var fields = new Field[count];
        for (var index = 0; index < count; index++)
        {
          if (offset + 3 > records.Length)
          {
            return;
          }

          fields[index] = new Field(records[offset], records[offset + 1], records[offset + 2]);
          offset += 3;
        }

        var developerBytes = 0;
        if ((header & 0x20) != 0)
        {
          if (offset >= records.Length)
          {
            return;
          }

          var developerCount = records[offset++];
          for (var index = 0; index < developerCount; index++)
          {
            if (offset + 3 > records.Length)
            {
              return;
            }

            developerBytes += records[offset + 1];
            offset += 3;
          }
        }

        definitions[localType] = new Definition(global, bigEndian, fields, developerBytes);
        continue;
      }

      if (definitions[localType] is not { } definition || !ReadData(records, ref offset, definition, null, points, messages, ref lastTimestamp))
      {
        return;
      }
    }
  }

  private static bool ReadData(ReadOnlySpan<byte> records, ref int offset, Definition definition, uint? headerTimestamp, List<TrackPoint> points, Messages messages, ref uint lastTimestamp)
  {
    var size = definition.Fields.Sum(field => field.Size) + definition.DeveloperBytes;
    if (offset + size > records.Length)
    {
      return false;
    }

    var message = records.Slice(offset, size);
    offset += size;
    if (definition.Global is not (RecordMessage or SessionMessage or FileIdMessage or ActivityMessage) && !definition.Fields.Any(field => field.Number == TimestampField))
    {
      return true;
    }

    var values = new Dictionary<int, long>();
    var at = 0;
    foreach (var field in definition.Fields)
    {
      if (Value(message.Slice(at, field.Size), field.BaseType, definition.BigEndian) is { } value)
      {
        values[field.Number] = value;
      }

      at += field.Size;
    }

    if (values.TryGetValue(TimestampField, out var stamp))
    {
      lastTimestamp = (uint)stamp;
    }

    if (definition.Global == RecordMessage)
    {
      var time = headerTimestamp ?? (values.TryGetValue(TimestampField, out var own) ? (uint)own : null);
      double? latitude = values.TryGetValue(0, out var semicirclesLatitude) ? semicirclesLatitude * 180.0 / 2_147_483_648.0 : null;
      double? longitude = values.TryGetValue(1, out var semicirclesLongitude) ? semicirclesLongitude * 180.0 / 2_147_483_648.0 : null;
      double? elevation = values.TryGetValue(78, out var enhanced) ? (enhanced / 5.0) - 500
          : values.TryGetValue(2, out var altitude) ? (altitude / 5.0) - 500
          : null;
      int? heartRate = values.TryGetValue(3, out var beats) ? (int)beats : null;
      double? distance = values.TryGetValue(5, out var hundredths) ? hundredths / 100.0 : null;
      points.Add(new TrackPoint(time is { } seconds ? Time(seconds) : null, latitude, longitude, elevation, heartRate, distance));
    }
    else if (definition.Global is SessionMessage or FileIdMessage or ActivityMessage)
    {
      var fields = definition.Global switch
      {
        SessionMessage => messages.Session,
        FileIdMessage => messages.FileId,
        _ => messages.Activity,
      };
      foreach (var (number, value) in values)
      {
        fields.TryAdd(number, value);
      }
    }

    return true;
  }

  /// <summary>A field's value as an integer; null for the base type's invalid value or a size the reader does not take apart.</summary>
  private static long? Value(ReadOnlySpan<byte> bytes, byte baseType, bool bigEndian)
  {
    switch (baseType & 0x1F)
    {
      case 0x00 when bytes.Length == 1:
      case 0x02 when bytes.Length == 1:
      case 0x0D when bytes.Length == 1:
        return bytes[0] == 0xFF ? null : bytes[0];
      case 0x0A when bytes.Length == 1:
        return bytes[0] == 0 ? null : bytes[0];
      case 0x01 when bytes.Length == 1:
        return bytes[0] == 0x7F ? null : (sbyte)bytes[0];
      case 0x03 when bytes.Length == 2:
      {
        var value = bigEndian ? BinaryPrimitives.ReadInt16BigEndian(bytes) : BinaryPrimitives.ReadInt16LittleEndian(bytes);
        return value == short.MaxValue ? null : value;
      }

      case 0x04 when bytes.Length == 2:
      case 0x0B when bytes.Length == 2:
      {
        var value = bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(bytes) : BinaryPrimitives.ReadUInt16LittleEndian(bytes);
        return value == ((baseType & 0x1F) == 0x04 ? ushort.MaxValue : 0) ? null : value;
      }

      case 0x05 when bytes.Length == 4:
      {
        var value = bigEndian ? BinaryPrimitives.ReadInt32BigEndian(bytes) : BinaryPrimitives.ReadInt32LittleEndian(bytes);
        return value == int.MaxValue ? null : value;
      }

      case 0x06 when bytes.Length == 4:
      case 0x0C when bytes.Length == 4:
      {
        var value = bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(bytes) : BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        return value == ((baseType & 0x1F) == 0x06 ? uint.MaxValue : 0) ? null : value;
      }

      default:
        return null;
    }
  }

  /// <summary>A FIT date-time: seconds since 1989-12-31 UTC; smaller values count from the device's power-on and are no time.</summary>
  private static DateTime? Time(long seconds) => seconds >= FirstAbsoluteTime ? FitEpoch.AddSeconds(seconds) : null;

  private readonly record struct Field(byte Number, byte Size, byte BaseType);

  /// <summary>The first value of each field of the session, file id and activity messages.</summary>
  private sealed class Messages
  {
    public Dictionary<int, long> Session { get; } = new();

    public Dictionary<int, long> FileId { get; } = new();

    public Dictionary<int, long> Activity { get; } = new();
  }

  private sealed record Definition(int Global, bool BigEndian, Field[] Fields, int DeveloperBytes);
}
