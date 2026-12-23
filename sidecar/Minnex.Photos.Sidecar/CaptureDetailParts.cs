using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The <c>capture</c> part of the minnex item detail read: camera, lens, exposure and video duration
/// from the minnex item's merged values, combined with the capture profile of the shown revision
/// (side, focal length, zoom step, modes, origin, source, video frame rate and codec, format and
/// pixels) and the canonical copy's file size. A minnex item without a profile yet writes the state
/// <c>not_classified</c>.
/// </summary>
internal sealed class CaptureDetailPart : IMinnexItemDetailPart
{
  public string Include => "capture";

  public void Write(Utf8JsonWriter writer, SqliteConnection connection, string minnexItemId, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(writer);
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT p.revision_id, json(p.doc), p.zoom_step, p.mapping_version, p.classified_at, c.size,
               EXISTS (SELECT 1 FROM file_copies AS clip WHERE clip.minnex_item_id = m.id AND clip.capture_role = 'motion_clip'),
               m.camera_make, m.camera_model, m.lens_model, m.aperture, m.exposure_time, m.iso, m.duration_seconds
        FROM minnex_items AS m
        JOIN file_copies AS c ON c.id = m.canonical_file_copy_id
        LEFT JOIN capture_profiles AS p ON p.revision_id = m.shown_revision_id
        WHERE m.id = $id;
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    using var reader = command.ExecuteReader();
    writer.WriteStartObject();
    if (!reader.Read() || reader.IsDBNull(0))
    {
      writer.WriteString("state", "not_classified");
      writer.WriteEndObject();
      return;
    }

    var profile = CaptureProfiles.Deserialize(reader.GetString(1));
    var live = reader.GetInt64(6) == 1;
    var cameraMake = reader.IsDBNull(7) ? null : reader.GetString(7);
    var cameraModel = reader.IsDBNull(8) ? null : reader.GetString(8);
    var lensModel = reader.IsDBNull(9) ? null : reader.GetString(9);
    var aperture = reader.IsDBNull(10) ? (double?)null : reader.GetDouble(10);
    var exposureTime = reader.IsDBNull(11) ? (double?)null : reader.GetDouble(11);
    var iso = reader.IsDBNull(12) ? (int?)null : reader.GetInt32(12);
    var durationSeconds = reader.IsDBNull(13) ? (double?)null : reader.GetDouble(13);
    var (lensClass, lensName) = CaptureProfiles.LensOf(
        cameraModel,
        CaptureProfiles.ModelWithoutMake(cameraMake, cameraModel),
        lensModel,
        profile.Side);
    writer.WriteString("state", "classified");
    writer.WriteString("revisionId", reader.GetString(0));
    writer.WriteString("format", profile.Format);
    writer.WriteString("formatKind", profile.FormatKind);
    if (profile.Pixels is [var width, var height])
    {
      writer.WriteStartArray("pixels");
      writer.WriteNumberValue(width);
      writer.WriteNumberValue(height);
      writer.WriteEndArray();
      writer.WriteNumber("megapixels", CaptureProfiles.JsRound((double)width * height / 100_000) / 10);
    }

    WriteString(writer, "make", cameraMake);
    WriteString(writer, "model", cameraModel);
    WriteString(writer, "side", profile.Side);
    WriteString(writer, "lensClass", lensClass);
    WriteString(writer, "lensName", lensName);
    if (profile.Focal35mm is { } focal)
    {
      writer.WriteNumber("focal35mm", focal);
    }

    if (!reader.IsDBNull(2))
    {
      writer.WriteNumber("zoomStep", reader.GetDouble(2));
    }

    writer.WriteStartArray("modes");
    foreach (var mode in CaptureFacetSource.ModesOf(CaptureProfileStore.ModeBits(profile.Modes), live))
    {
      writer.WriteStringValue(mode);
    }

    writer.WriteEndArray();
    writer.WriteString("originKind", profile.OriginKind);
    WriteString(writer, "originApp", profile.OriginApp);
    writer.WriteBoolean("cameraData", profile.CameraData);
    var hasAperture = aperture is { } fNumber && double.IsFinite(fNumber);
    var hasExposureTime = exposureTime is { } exposureSeconds && double.IsFinite(exposureSeconds);
    if (hasAperture || hasExposureTime || iso is not null)
    {
      writer.WriteStartObject("exposure");
      WriteNumber(writer, "fNumber", aperture);
      WriteNumber(writer, "exposureSeconds", exposureTime);
      if (iso is { } isoValue)
      {
        writer.WriteNumber("iso", isoValue);
      }

      writer.WriteEndObject();
    }

    if (profile.Video is not null || profile.FormatKind == CaptureProfiles.VideoKind)
    {
      writer.WriteStartObject("video");
      WriteNumber(writer, "durationSeconds", durationSeconds);
      WriteNumber(writer, "framesPerSecond", profile.Video?.FramesPerSecond);
      WriteString(writer, "codec", profile.Video?.Codec);
      writer.WriteEndObject();
    }

    writer.WriteString("sourceKey", profile.SourceKey);
    writer.WriteString("sourceKind", profile.SourceKind);
    writer.WriteNumber("fileSize", reader.GetInt64(5));
    writer.WriteNumber("mappingVersion", reader.GetInt32(3));
    writer.WriteString("classifiedAt", reader.GetString(4));
    writer.WriteEndObject();
  }

  private static void WriteString(Utf8JsonWriter writer, string name, string? value)
  {
    if (value is not null)
    {
      writer.WriteString(name, value);
    }
  }

  private static void WriteNumber(Utf8JsonWriter writer, string name, double? value)
  {
    if (value is { } number && double.IsFinite(number))
    {
      writer.WriteNumber(name, number);
    }
  }
}

/// <summary>
/// The <c>color</c> part of the minnex item detail read: the colour profile of the small tier the
/// minnex item shows, with the shade's label. Without a current profile it writes the state
/// <c>no_thumbnail</c> when the shown revision has no small tier, else <c>not_analyzed</c>.
/// </summary>
internal sealed class ColorDetailPart : IMinnexItemDetailPart
{
  public string Include => "color";

  public void Write(Utf8JsonWriter writer, SqliteConnection connection, string minnexItemId, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(writer);
    ArgumentNullException.ThrowIfNull(connection);
    var stored = ColorProfileStore.ReadCurrent(connection, minnexItemId);
    writer.WriteStartObject();
    if (stored is null)
    {
      writer.WriteString("state", HasSmallTier(connection, minnexItemId) ? "not_analyzed" : "no_thumbnail");
      writer.WriteEndObject();
      return;
    }

    var profile = stored.Profile;
    writer.WriteString("state", "analyzed");
    writer.WriteStartArray("palette");
    foreach (var swatch in profile.Palette)
    {
      writer.WriteStartObject();
      writer.WriteString("hex", swatch.Hex);
      writer.WriteNumber("share", swatch.Share);
      writer.WriteBoolean("background", swatch.IsBackground);
      writer.WriteBoolean("skin", (swatch.Flags & ColorSwatch.SkinFlag) != 0);
      writer.WriteStartArray("lab");
      writer.WriteNumberValue(swatch.L);
      writer.WriteNumberValue(swatch.A);
      writer.WriteNumberValue(swatch.B);
      writer.WriteEndArray();
      writer.WriteEndObject();
    }

    writer.WriteEndArray();
    writer.WriteString("dominant", profile.Dominant);
    writer.WriteStartArray("dominantHsv");
    foreach (var value in profile.DominantHsv)
    {
      writer.WriteNumberValue(value);
    }

    writer.WriteEndArray();
    writer.WriteString("family", profile.Family);
    writer.WriteString("category", profile.Category);
    writer.WriteString("shade", profile.Shade);
    writer.WriteString("shadeLabel", ColorNames.ShadeLabel(profile.Shade));
    writer.WriteString("hueSegment", profile.HueSegment);
    writer.WriteString("temperature", profile.Temperature);
    if (profile.Kelvin is { } kelvin)
    {
      writer.WriteNumber("kelvin", kelvin);
    }

    writer.WriteNumber("saturation", profile.Saturation);
    writer.WriteNumber("brightness", profile.Brightness);
    writer.WriteNumber("contrast", profile.Contrast);
    writer.WriteNumber("dynamicRange", profile.DynamicRange);
    writer.WriteNumber("colorfulness", profile.Colorfulness);
    writer.WriteString("variety", profile.Variety);
    writer.WriteBoolean("blackAndWhite", profile.BlackAndWhite);
    if (profile.Key is { } key)
    {
      writer.WriteString("key", key);
    }

    writer.WriteString("tileColor", profile.TileColor);
    writer.WriteStartArray("toneBands");
    foreach (var band in ColorBands.ToneLeaves(profile))
    {
      writer.WriteStringValue(ColorFacetSource.ToneNode(band));
    }

    writer.WriteEndArray();
    writer.WriteNumber("algorithmVersion", profile.AlgorithmVersion);
    writer.WriteString("sourceRevisionId", stored.SourceRevisionId);
    writer.WriteEndObject();
  }

  private static bool HasSmallTier(SqliteConnection connection, string minnexItemId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT EXISTS (SELECT 1 FROM minnex_items AS m
                       JOIN thumbnail_artifacts AS t ON t.revision_id = m.shown_revision_id AND t.size_tier = 'small'
                       WHERE m.id = $id);
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 1;
  }
}
