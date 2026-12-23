using System.Runtime.InteropServices;
using System.Text;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The binary form of a geodata index, kept in the index folder so a start reads the index instead
/// of parsing the source datasets again. A file names its kind, format version and the source files
/// (path, size and write time) it was built from; a mismatch makes the index stale. Files are
/// written to a temporary name and moved into place, so a crash never leaves a half-written index.
/// </summary>
public static class GeodataIndexFile
{
  private const string Magic = "MINNEX-GEODATA";

  /// <summary>A description of the source files that changes when any of them changes.</summary>
  public static string SourceSignature(IEnumerable<string> sourceFiles)
  {
    var builder = new StringBuilder();
    foreach (var file in sourceFiles.OrderBy(file => file, StringComparer.Ordinal))
    {
      var info = new FileInfo(file);
      builder.Append(Path.GetFullPath(file)).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append(';');
    }

    return builder.ToString();
  }

  /// <summary>Opens the index at <paramref name="path"/> when it exists and matches; null otherwise.</summary>
  public static BinaryReader? OpenReader(string path, string kind, int version, string signature)
  {
    if (!File.Exists(path))
    {
      return null;
    }

    BinaryReader? reader = null;
    try
    {
      reader = new BinaryReader(new BufferedStream(File.OpenRead(path), 1 << 20), Encoding.UTF8);
      if (reader.ReadString() == Magic && reader.ReadString() == kind && reader.ReadInt32() == version && reader.ReadString() == signature)
      {
        return reader;
      }
    }
    catch (Exception ex) when (ex is IOException or EndOfStreamException or UnauthorizedAccessException)
    {
    }

    reader?.Dispose();
    return null;
  }

  /// <summary>Writes an index through <paramref name="write"/> and moves it into place.</summary>
  public static void Write(string path, string kind, int version, string signature, Action<BinaryWriter> write)
  {
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
    var staged = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
    try
    {
      using (var writer = new BinaryWriter(new BufferedStream(File.Create(staged), 1 << 20), Encoding.UTF8))
      {
        writer.Write(Magic);
        writer.Write(kind);
        writer.Write(version);
        writer.Write(signature);
        write(writer);
      }

      File.Move(staged, path, overwrite: true);
    }
    finally
    {
      if (File.Exists(staged))
      {
        File.Delete(staged);
      }
    }
  }

  public static void WriteArray<T>(this BinaryWriter writer, T[] values)
          where T : unmanaged
  {
    writer.Write(values.Length);
    writer.Write(MemoryMarshal.AsBytes(values.AsSpan()));
  }

  public static T[] ReadArray<T>(this BinaryReader reader)
          where T : unmanaged
  {
    var values = new T[reader.ReadInt32()];
    var bytes = MemoryMarshal.AsBytes(values.AsSpan());
    while (!bytes.IsEmpty)
    {
      var read = reader.Read(bytes);
      if (read == 0)
      {
        throw new EndOfStreamException("A geodata index ends inside an array.");
      }

      bytes = bytes[read..];
    }

    return values;
  }

  public static void WriteStrings(this BinaryWriter writer, IReadOnlyList<string> values)
  {
    writer.Write(values.Count);
    foreach (var value in values)
    {
      writer.Write(value);
    }
  }

  public static string[] ReadStrings(this BinaryReader reader)
  {
    var values = new string[reader.ReadInt32()];
    for (var i = 0; i < values.Length; i++)
    {
      values[i] = reader.ReadString();
    }

    return values;
  }
}

/// <summary>Distances and small conversions on WGS 84 positions.</summary>
public static class GeoMath
{
  private const double Radians = Math.PI / 180;

  /// <summary>Metres between two positions along the sphere of the mean earth radius (haversine).</summary>
  public static double Metres(double lat1, double lon1, double lat2, double lon2)
  {
    var dLat = Math.Sin((lat2 - lat1) * Radians / 2);
    var dLon = Math.Sin((lon2 - lon1) * Radians / 2);
    var h = (dLat * dLat) + (Math.Cos(lat1 * Radians) * Math.Cos(lat2 * Radians) * dLon * dLon);
    return 12_742_000 * Math.Asin(Math.Sqrt(Math.Min(1, h)));
  }

  /// <summary>Degrees of latitude that span <paramref name="metres"/> (a slight overestimate, for search windows).</summary>
  public static double LatitudeDegrees(double metres) => metres / 110_000;

  /// <summary>Degrees of longitude that span <paramref name="metres"/> at <paramref name="lat"/> (a slight overestimate).</summary>
  public static double LongitudeDegrees(double metres, double lat) =>
          metres / (110_000 * Math.Max(0.01, Math.Cos(Math.Min(89.9, Math.Abs(lat)) * Radians)));

  public static bool IsPosition(double lat, double lon) =>
          double.IsFinite(lat) && double.IsFinite(lon) && lat is >= -90 and <= 90 && lon is >= -180 and <= 180 && !(lat == 0 && lon == 0);
}
