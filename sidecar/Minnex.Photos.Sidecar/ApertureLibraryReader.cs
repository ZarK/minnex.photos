using System.Buffers;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

internal readonly record struct CatalogueCandidate(
    string Field,
    string Source,
    string RawValue,
    string NormalizedValue,
    string ValueType);

/// <summary>
/// Reads Apple Aperture 3.x libraries (<c>.aplibrary</c>, data model version 110) strictly read-only and immutable.
/// Covers both Aperture 3.1–3.2 (<c>Database/Library.apdb</c> + <c>Database/Properties.apdb</c>) and Aperture 3.3–3.6
/// (<c>Database/apdb/Library.apdb</c> + optional <c>Database/apdb/Properties.apdb</c>).
/// </summary>
internal sealed class ApertureLibraryReader : ICatalogueReader
{
  public const string SourceCategory = "aperture_library";
  public const string AdapterName = "aperture_library";
  public const string SupportedDatabaseMajorVersion = "110";

  // Seconds between Unix epoch (1970-01-01T00:00:00Z) and Apple CoreData / Mac Absolute Time epoch (2001-01-01T00:00:00Z).
  private const long MacEpochUnixOffsetSeconds = 978_307_200L;

  private static readonly JsonWriterOptions WriterOptions = new()
  {
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
  };

  public string Kind => "aperture";

  public IReadOnlyList<string> PreviewFolderNames { get; } = new[] { "Previews", "Thumbnails" };

  public IReadOnlyList<string> RecordFiles { get; } = new[]
  {
    "Database/apdb/Library.apdb",
    "Database/apdb/Properties.apdb",
    "Database/Library.apdb",
    "Database/Properties.apdb",
  };

  public static IReadOnlyList<(string Field, string Source)> Sources { get; } = new[]
  {
    ("timestamp", "aperture_library:imageDate"),
    ("latitude", "aperture_library:exifLatitude"),
    ("longitude", "aperture_library:exifLongitude"),
    ("title", "aperture_library:name"),
    ("description", "aperture_library:iptc.Caption/Abstract"),
    ("keywords", "aperture_library:keywords"),
    ("rating", "aperture_library:mainRating"),
    ("image_width", "aperture_library:masterWidth"),
    ("image_height", "aperture_library:masterHeight"),
  };

  public bool IsCatalogue(string name, bool isFolder) =>
      isFolder
      && name.Length > ".aplibrary".Length
      && name.EndsWith(".aplibrary", StringComparison.OrdinalIgnoreCase);

  public CatalogueRead Read(string catalogueAbsolutePath, CancellationToken cancellationToken)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(catalogueAbsolutePath);
    cancellationToken.ThrowIfCancellationRequested();

    var fullRoot = catalogueAbsolutePath;
    try
    {
      fullRoot = Path.GetFullPath(catalogueAbsolutePath);
      if (!Directory.Exists(fullRoot))
      {
        return Failure("the library folder was not found");
      }

      var libraryDb = ResolveRecordFile(fullRoot, "Database/apdb/Library.apdb")
          ?? ResolveRecordFile(fullRoot, "Database/Library.apdb");
      if (libraryDb is null)
      {
        return Failure("Library.apdb was not found");
      }

      var propertiesDb = libraryDb.EndsWith(Path.Combine("apdb", "Library.apdb"), StringComparison.OrdinalIgnoreCase)
          ? ResolveRecordFile(fullRoot, "Database/apdb/Properties.apdb")
          : ResolveRecordFile(fullRoot, "Database/Properties.apdb");

      using var library = OpenImmutableReadOnly(libraryDb);
      var tables = ReadTables(library);
      if (!tables.Contains("RKMaster") || !tables.Contains("RKVersion"))
      {
        return Failure("Library.apdb does not have the Aperture 3 RKMaster and RKVersion tables");
      }

      if (tables.Contains("RKAdminData") && ReadMajorVersion(library) is { } major && major != SupportedDatabaseMajorVersion)
      {
        return Failure($"database version {major} is not supported");
      }

      var masterColumns = ReadColumns(library, "RKMaster");
      var versionColumns = ReadColumns(library, "RKVersion");
      if (!masterColumns.Contains("uuid") || !masterColumns.Contains("imagePath")
          || !versionColumns.Contains("modelId") || !versionColumns.Contains("masterUuid"))
      {
        return Failure("Library.apdb is missing required RKMaster or RKVersion columns");
      }

      var volumes = tables.Contains("RKVolume") ? ReadVolumes(library) : new Dictionary<string, string>(StringComparer.Ordinal);
      var folders = tables.Contains("RKFolder") ? ReadFolders(library) : new Dictionary<string, string>(StringComparer.Ordinal);
      var keywordsByVersion = tables.Contains("RKKeyword") && tables.Contains("RKKeywordForVersion")
          ? ReadKeywords(library)
          : new Dictionary<long, List<string>>();
      var albumsByVersion = tables.Contains("RKAlbum") && tables.Contains("RKAlbumVersion")
          ? ReadAlbums(library)
          : new Dictionary<long, List<string>>();

      Dictionary<long, Dictionary<string, object>> propertiesByVersion;
      if (propertiesDb is not null)
      {
        using var properties = OpenImmutableReadOnly(propertiesDb);
        propertiesByVersion = ReadProperties(properties, cancellationToken);
      }
      else
      {
        propertiesByVersion = new Dictionary<long, Dictionary<string, object>>();
      }

      var masters = ReadMasters(library, masterColumns, volumes, cancellationToken);
      var records = ReadVersions(library, versionColumns, masters, folders, keywordsByVersion, albumsByVersion, propertiesByVersion, cancellationToken);
      return new CatalogueRead(null, records);
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      return Failure(SanitizeReason(ex.Message, fullRoot));
    }
  }

  /// <summary>Maps one Aperture catalogue record's stored values to normalized candidates.</summary>
  public static IReadOnlyList<CatalogueCandidate> Candidates(JsonElement values)
  {
    if (values.ValueKind != JsonValueKind.Object)
    {
      return Array.Empty<CatalogueCandidate>();
    }

    var candidates = new List<CatalogueCandidate>();
    AddTimestamp(candidates, values);
    AddCoordinates(candidates, values);
    AddText(candidates, values, "name", "title", "aperture_library:name");
    AddText(candidates, values, "iptc.Caption/Abstract", "description", "aperture_library:iptc.Caption/Abstract");
    AddKeywords(candidates, values);
    AddRating(candidates, values);
    AddDimensions(candidates, values);
    return candidates;
  }

  internal static string ImmutableReadOnlyConnectionString(string absolutePath)
  {
    var fullPath = Path.GetFullPath(absolutePath);
    var uri = new Uri(fullPath).AbsoluteUri;
    return new SqliteConnectionStringBuilder
    {
      DataSource = $"{uri}?immutable=1",
      Mode = SqliteOpenMode.ReadOnly,
      Pooling = false,
    }.ToString();
  }

  private static SqliteConnection OpenImmutableReadOnly(string absolutePath)
  {
    var connection = new SqliteConnection(ImmutableReadOnlyConnectionString(absolutePath));
    connection.Open();
    return connection;
  }

  private static string? ResolveRecordFile(string catalogueRoot, string relativePath) =>
      CatalogueReaders.ResolveInsideRoot(catalogueRoot, relativePath)?.FullName;

  private static CatalogueRead Failure(string reason) =>
      new($"This Aperture library could not be read: {reason}.", Array.Empty<CatalogueRecord>());

  private static string SanitizeReason(string message, string catalogueRoot)
  {
    if (string.IsNullOrWhiteSpace(message))
    {
      return "the database could not be opened";
    }

    var cleaned = message.Trim().TrimEnd('.');
    if (catalogueRoot.Length > 0)
    {
      var folderName = Path.GetFileName(catalogueRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
      if (!string.IsNullOrEmpty(folderName))
      {
        cleaned = cleaned.Replace(catalogueRoot, folderName, StringComparison.OrdinalIgnoreCase);
        cleaned = cleaned.Replace(catalogueRoot.Replace('\\', '/'), folderName, StringComparison.OrdinalIgnoreCase);
        if (Uri.TryCreate(catalogueRoot, UriKind.Absolute, out var rootUri))
        {
          cleaned = cleaned.Replace(rootUri.AbsoluteUri, folderName, StringComparison.OrdinalIgnoreCase);
        }
      }
    }

    return cleaned.Length == 0 ? "the database could not be opened" : cleaned;
  }

  private static HashSet<string> ReadTables(SqliteConnection connection)
  {
    var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table';";
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      tables.Add(reader.GetString(0));
    }

    return tables;
  }

  private static HashSet<string> ReadColumns(SqliteConnection connection, string table)
  {
    var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    using var command = connection.CreateCommand();
    command.CommandText = $"PRAGMA table_info(\"{table}\");";
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      columns.Add(reader.GetString(1));
    }

    return columns;
  }

  private static string? ReadMajorVersion(SqliteConnection connection)
  {
    var columns = ReadColumns(connection, "RKAdminData");
    if (!columns.Contains("propertyArea") || !columns.Contains("propertyName") || !columns.Contains("propertyValue"))
    {
      return null;
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT propertyValue
        FROM RKAdminData
        WHERE propertyArea = 'database' AND propertyName = 'versionMajor'
        LIMIT 1;
        """;
    return command.ExecuteScalar()?.ToString();
  }

  private static Dictionary<string, string> ReadVolumes(SqliteConnection connection)
  {
    var volumes = new Dictionary<string, string>(StringComparer.Ordinal);
    var columns = ReadColumns(connection, "RKVolume");
    if (!columns.Contains("uuid") || !columns.Contains("name"))
    {
      return volumes;
    }

    using var command = connection.CreateCommand();
    command.CommandText = "SELECT uuid, name FROM RKVolume WHERE uuid IS NOT NULL AND name IS NOT NULL;";
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      volumes[reader.GetString(0)] = reader.GetString(1);
    }

    return volumes;
  }

  private static Dictionary<string, string> ReadFolders(SqliteConnection connection)
  {
    var folders = new Dictionary<string, string>(StringComparer.Ordinal);
    var columns = ReadColumns(connection, "RKFolder");
    if (!columns.Contains("uuid") || !columns.Contains("name"))
    {
      return folders;
    }

    using var command = connection.CreateCommand();
    command.CommandText = "SELECT uuid, name FROM RKFolder WHERE uuid IS NOT NULL AND name IS NOT NULL AND name <> '';";
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      folders[reader.GetString(0)] = reader.GetString(1);
    }

    return folders;
  }

  private static Dictionary<long, List<string>> ReadKeywords(SqliteConnection connection)
  {
    var result = new Dictionary<long, List<string>>();
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT kv.versionId, k.name
        FROM RKKeywordForVersion AS kv
        JOIN RKKeyword AS k ON k.modelId = kv.keywordId
        WHERE k.name IS NOT NULL AND k.name <> ''
        ORDER BY kv.versionId, k.modelId;
        """;
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var versionId = reader.GetInt64(0);
      if (!result.TryGetValue(versionId, out var list))
      {
        result[versionId] = list = new List<string>();
      }

      list.Add(reader.GetString(1));
    }

    return result;
  }

  private static Dictionary<long, List<string>> ReadAlbums(SqliteConnection connection)
  {
    var result = new Dictionary<long, List<string>>();
    var albumColumns = ReadColumns(connection, "RKAlbum");
    if (!albumColumns.Contains("modelId") || !albumColumns.Contains("name"))
    {
      return result;
    }

    var magicFilter = albumColumns.Contains("isMagic") ? "AND COALESCE(a.isMagic, 0) = 0" : string.Empty;
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT av.versionId, a.name
        FROM RKAlbumVersion AS av
        JOIN RKAlbum AS a ON a.modelId = av.albumId
        WHERE a.name IS NOT NULL AND a.name <> '' {magicFilter}
        ORDER BY av.versionId, a.modelId;
        """;
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var versionId = reader.GetInt64(0);
      if (!result.TryGetValue(versionId, out var list))
      {
        result[versionId] = list = new List<string>();
      }

      list.Add(reader.GetString(1));
    }

    return result;
  }

  private static Dictionary<long, Dictionary<string, object>> ReadProperties(SqliteConnection connection, CancellationToken cancellationToken)
  {
    var properties = new Dictionary<long, Dictionary<string, object>>();
    var tables = ReadTables(connection);
    var hasStrings = tables.Contains("RKUniqueString");

    void Set(long versionId, string key, object value)
    {
      if (!properties.TryGetValue(versionId, out var map))
      {
        properties[versionId] = map = new Dictionary<string, object>(StringComparer.Ordinal);
      }

      map.TryAdd(key, value);
    }

    if (tables.Contains("RKExifStringProperty") && hasStrings)
    {
      using var cmd = connection.CreateCommand();
      cmd.CommandText = """
          SELECT p.versionId, p.propertyKey, s.stringProperty
          FROM RKExifStringProperty AS p
          JOIN RKUniqueString AS s ON s.modelId = p.stringId
          WHERE p.propertyKey IS NOT NULL AND s.stringProperty IS NOT NULL
          ORDER BY p.versionId, p.modelId;
          """;
      using var reader = cmd.ExecuteReader();
      while (reader.Read())
      {
        cancellationToken.ThrowIfCancellationRequested();
        Set(reader.GetInt64(0), $"exif.{reader.GetString(1)}", reader.GetString(2));
      }
    }

    if (tables.Contains("RKExifNumberProperty"))
    {
      using var cmd = connection.CreateCommand();
      cmd.CommandText = """
          SELECT versionId, propertyKey, numberProperty
          FROM RKExifNumberProperty
          WHERE propertyKey IS NOT NULL AND numberProperty IS NOT NULL
          ORDER BY versionId, modelId;
          """;
      using var reader = cmd.ExecuteReader();
      while (reader.Read())
      {
        cancellationToken.ThrowIfCancellationRequested();
        Set(reader.GetInt64(0), $"exif.{reader.GetString(1)}", reader.GetValue(2));
      }
    }

    if (tables.Contains("RKIptcProperty") && hasStrings)
    {
      using var cmd = connection.CreateCommand();
      cmd.CommandText = """
          SELECT p.versionId, p.propertyKey, s.stringProperty
          FROM RKIptcProperty AS p
          JOIN RKUniqueString AS s ON s.modelId = p.stringId
          WHERE p.propertyKey IS NOT NULL AND s.stringProperty IS NOT NULL
          ORDER BY p.versionId, p.modelId;
          """;
      using var reader = cmd.ExecuteReader();
      while (reader.Read())
      {
        cancellationToken.ThrowIfCancellationRequested();
        Set(reader.GetInt64(0), $"iptc.{reader.GetString(1)}", reader.GetString(2));
      }
    }

    if (tables.Contains("RKOtherProperty"))
    {
      using var cmd = connection.CreateCommand();
      cmd.CommandText = hasStrings
          ? """
            SELECT p.versionId, p.propertyKey, s.stringProperty, p.numberProperty
            FROM RKOtherProperty AS p
            LEFT JOIN RKUniqueString AS s ON s.modelId = p.stringId
            WHERE p.propertyKey IS NOT NULL
            ORDER BY p.versionId, p.modelId;
            """
          : """
            SELECT versionId, propertyKey, NULL, numberProperty
            FROM RKOtherProperty
            WHERE propertyKey IS NOT NULL
            ORDER BY versionId, modelId;
            """;
      using var reader = cmd.ExecuteReader();
      while (reader.Read())
      {
        cancellationToken.ThrowIfCancellationRequested();
        var versionId = reader.GetInt64(0);
        var key = reader.GetString(1);
        if (!reader.IsDBNull(2))
        {
          Set(versionId, $"other.{key}", reader.GetString(2));
        }
        else if (!reader.IsDBNull(3))
        {
          Set(versionId, $"other.{key}", reader.GetValue(3));
        }
      }
    }

    return properties;
  }

  private sealed record MasterRow(
      string Uuid,
      string? Name,
      string? FileName,
      bool IsReference,
      string? NormalizedImagePath,
      string? VolumeName);

  private static Dictionary<string, MasterRow> ReadMasters(
      SqliteConnection connection,
      HashSet<string> columns,
      Dictionary<string, string> volumes,
      CancellationToken cancellationToken)
  {
    var masters = new Dictionary<string, MasterRow>(StringComparer.Ordinal);
    var nameExpr = columns.Contains("name") ? "name" : "NULL";
    var fileNameExpr = columns.Contains("fileName") ? "fileName" : "NULL";
    var refExpr = columns.Contains("fileIsReference") ? "COALESCE(fileIsReference, 0)" : "0";
    var volExpr = columns.Contains("fileVolumeUuid") ? "fileVolumeUuid" : "NULL";

    using var command = connection.CreateCommand();
    command.CommandText = $"SELECT uuid, {nameExpr}, {fileNameExpr}, {refExpr}, imagePath, {volExpr} FROM RKMaster WHERE uuid IS NOT NULL;";
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      cancellationToken.ThrowIfCancellationRequested();
      var uuid = reader.GetString(0);
      var rawPath = reader.IsDBNull(4) ? null : reader.GetString(4);
      var normalizedPath = CatalogueReaders.TryNormalizeSafePath(rawPath, out var clean) ? clean : null;
      var volumeUuid = reader.IsDBNull(5) ? null : reader.GetString(5);
      var volumeName = volumeUuid is not null && volumes.TryGetValue(volumeUuid, out var vName) ? vName : null;
      masters[uuid] = new MasterRow(
          uuid,
          reader.IsDBNull(1) ? null : reader.GetString(1),
          reader.IsDBNull(2) ? null : reader.GetString(2),
          reader.GetInt64(3) != 0,
          normalizedPath,
          volumeName);
    }

    return masters;
  }

  private static IReadOnlyList<CatalogueRecord> ReadVersions(
      SqliteConnection connection,
      HashSet<string> columns,
      Dictionary<string, MasterRow> masters,
      Dictionary<string, string> folders,
      Dictionary<long, List<string>> keywordsByVersion,
      Dictionary<long, List<string>> albumsByVersion,
      Dictionary<long, Dictionary<string, object>> propertiesByVersion,
      CancellationToken cancellationToken)
  {
    string Col(string name) => columns.Contains(name) ? name : "NULL";

    var records = new List<CatalogueRecord>();
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT modelId, {Col("uuid")}, masterUuid, {Col("name")}, {Col("versionNumber")},
               {Col("projectUuid")}, {Col("imageDate")}, {Col("imageTimeZoneName")},
               {Col("mainRating")}, {Col("isFlagged")}, {Col("colorLabelIndex")},
               {Col("rotation")}, {Col("masterWidth")}, {Col("masterHeight")},
               {Col("exifLatitude")}, {Col("exifLongitude")},
               {Col("isOriginal")}, {Col("isHidden")}, {Col("isInTrash")}, {Col("showInLibrary")}
        FROM RKVersion
        WHERE masterUuid IS NOT NULL
        ORDER BY modelId;
        """;
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      cancellationToken.ThrowIfCancellationRequested();
      var modelId = reader.GetInt64(0);
      var recordId = reader.IsDBNull(1) ? modelId.ToString(CultureInfo.InvariantCulture) : reader.GetString(1);
      var masterUuid = reader.GetString(2);
      if (!masters.TryGetValue(masterUuid, out var master) || master.NormalizedImagePath is null)
      {
        continue;
      }

      var insidePath = master.IsReference ? null : $"Masters/{master.NormalizedImagePath}";
      var outsidePath = master.IsReference ? master.NormalizedImagePath : null;
      var projectUuid = reader.IsDBNull(5) ? null : reader.GetString(5);
      var projectName = projectUuid is not null && folders.TryGetValue(projectUuid, out var folderName) ? folderName : null;

      var values = BuildValuesJson(
          reader,
          master,
          projectName,
          keywordsByVersion.GetValueOrDefault(modelId),
          albumsByVersion.GetValueOrDefault(modelId),
          propertiesByVersion.GetValueOrDefault(modelId));
      records.Add(new CatalogueRecord(recordId, insidePath, outsidePath, values));
    }

    return records;
  }

  private static JsonElement BuildValuesJson(
      SqliteDataReader reader,
      MasterRow master,
      string? projectName,
      List<string>? keywords,
      List<string>? albums,
      Dictionary<string, object>? properties)
  {
    var buffer = new ArrayBufferWriter<byte>(512);
    using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
    {
      writer.WriteStartObject();
      WriteOptionalString(writer, "name", reader, 3);
      WriteOptionalInt64(writer, "versionNumber", reader, 4);
      WriteOptionalDouble(writer, "imageDate", reader, 6);
      WriteOptionalString(writer, "imageTimeZoneName", reader, 7);
      WriteOptionalInt64(writer, "mainRating", reader, 8);
      WriteOptionalInt64(writer, "isFlagged", reader, 9);
      WriteOptionalInt64(writer, "colorLabelIndex", reader, 10);
      WriteOptionalInt64(writer, "rotation", reader, 11);
      WriteOptionalInt64(writer, "masterWidth", reader, 12);
      WriteOptionalInt64(writer, "masterHeight", reader, 13);
      WriteOptionalDouble(writer, "exifLatitude", reader, 14);
      WriteOptionalDouble(writer, "exifLongitude", reader, 15);
      WriteOptionalInt64(writer, "isOriginal", reader, 16);
      WriteOptionalInt64(writer, "isHidden", reader, 17);
      WriteOptionalInt64(writer, "isInTrash", reader, 18);
      WriteOptionalInt64(writer, "showInLibrary", reader, 19);

      if (!string.IsNullOrEmpty(master.Name))
      {
        writer.WriteString("masterName", master.Name);
      }

      if (!string.IsNullOrEmpty(master.FileName))
      {
        writer.WriteString("fileName", master.FileName);
      }

      writer.WriteNumber("fileIsReference", master.IsReference ? 1 : 0);
      if (!string.IsNullOrEmpty(master.VolumeName))
      {
        writer.WriteString("volumeName", master.VolumeName);
      }

      if (!string.IsNullOrEmpty(projectName))
      {
        writer.WriteString("projectName", projectName);
      }

      if (keywords is { Count: > 0 })
      {
        writer.WriteStartArray("keywords");
        foreach (var keyword in keywords)
        {
          writer.WriteStringValue(keyword);
        }

        writer.WriteEndArray();
      }

      if (albums is { Count: > 0 })
      {
        writer.WriteStartArray("albums");
        foreach (var album in albums)
        {
          writer.WriteStringValue(album);
        }

        writer.WriteEndArray();
      }

      if (properties is { Count: > 0 })
      {
        foreach (var (key, value) in properties.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
          switch (value)
          {
            case string text:
              writer.WriteString(key, text);
              break;
            case long i64:
              writer.WriteNumber(key, i64);
              break;
            case double f64 when double.IsFinite(f64):
              writer.WriteNumber(key, f64);
              break;
            case int i32:
              writer.WriteNumber(key, i32);
              break;
          }
        }
      }

      writer.WriteEndObject();
    }

    using var doc = JsonDocument.Parse(buffer.WrittenMemory);
    return doc.RootElement.Clone();
  }

  private static void WriteOptionalString(Utf8JsonWriter writer, string name, SqliteDataReader reader, int ordinal)
  {
    if (!reader.IsDBNull(ordinal) && reader.GetValue(ordinal)?.ToString() is { Length: > 0 } text)
    {
      writer.WriteString(name, text);
    }
  }

  private static void WriteOptionalInt64(Utf8JsonWriter writer, string name, SqliteDataReader reader, int ordinal)
  {
    if (!reader.IsDBNull(ordinal))
    {
      var raw = reader.GetValue(ordinal);
      if (raw is byte[])
      {
        throw new InvalidDataException($"Column '{name}' contains a non-numeric value");
      }

      try
      {
        writer.WriteNumber(name, Convert.ToInt64(raw, CultureInfo.InvariantCulture));
      }
      catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
      {
        throw new InvalidDataException($"Column '{name}' contains a non-numeric value", ex);
      }
    }
  }

  private static void WriteOptionalDouble(Utf8JsonWriter writer, string name, SqliteDataReader reader, int ordinal)
  {
    if (!reader.IsDBNull(ordinal))
    {
      var raw = reader.GetValue(ordinal);
      if (raw is byte[])
      {
        throw new InvalidDataException($"Column '{name}' contains a non-numeric value");
      }

      double value;
      try
      {
        value = Convert.ToDouble(raw, CultureInfo.InvariantCulture);
      }
      catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
      {
        throw new InvalidDataException($"Column '{name}' contains a non-numeric value", ex);
      }

      if (double.IsFinite(value))
      {
        writer.WriteNumber(name, value);
      }
    }
  }

  private static void AddTimestamp(List<CatalogueCandidate> candidates, JsonElement values)
  {
    if (!TryGetDouble(values, "imageDate", out var macSeconds, out var raw))
    {
      return;
    }

    var unixSecondsDouble = Math.Round(macSeconds) + MacEpochUnixOffsetSeconds;
    if (unixSecondsDouble < DateTimeOffset.MinValue.ToUnixTimeSeconds()
        || unixSecondsDouble > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
    {
      return;
    }

    var utc = DateTimeOffset.FromUnixTimeSeconds((long)unixSecondsDouble).UtcDateTime;
    if (utc.Year < 1971)
    {
      return;
    }

    var normalized = utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    candidates.Add(new CatalogueCandidate("timestamp", "aperture_library:imageDate", raw, normalized, "datetime"));
  }

  private static void AddCoordinates(List<CatalogueCandidate> candidates, JsonElement values)
  {
    if (!TryGetDouble(values, "exifLatitude", out var lat, out var rawLat)
        || !TryGetDouble(values, "exifLongitude", out var lon, out var rawLon)
        || lat is < -90 or > 90
        || lon is < -180 or > 180
        || (lat == 0 && lon == 0))
    {
      return;
    }

    var (normLat, latWarning) = MetadataValueNormalization.Normalize("coordinate", values.GetProperty("exifLatitude"), rawLat);
    var (normLon, lonWarning) = MetadataValueNormalization.Normalize("coordinate", values.GetProperty("exifLongitude"), rawLon);
    if (latWarning is not null || lonWarning is not null || normLat is null || normLon is null)
    {
      return;
    }

    candidates.Add(new CatalogueCandidate("latitude", "aperture_library:exifLatitude", rawLat, normLat, "coordinate"));
    candidates.Add(new CatalogueCandidate("longitude", "aperture_library:exifLongitude", rawLon, normLon, "coordinate"));
  }

  private static void AddText(List<CatalogueCandidate> candidates, JsonElement values, string property, string field, string source)
  {
    if (!values.TryGetProperty(property, out var element) || element.ValueKind != JsonValueKind.String)
    {
      return;
    }

    var raw = element.GetString();
    if (string.IsNullOrWhiteSpace(raw))
    {
      return;
    }

    var (normalized, warning) = MetadataValueNormalization.Normalize("string", element, raw);
    if (warning is null && !string.IsNullOrWhiteSpace(normalized))
    {
      candidates.Add(new CatalogueCandidate(field, source, raw, normalized, "string"));
    }
  }

  private static void AddKeywords(List<CatalogueCandidate> candidates, JsonElement values)
  {
    if (!values.TryGetProperty("keywords", out var keywords) || keywords.ValueKind != JsonValueKind.Array)
    {
      return;
    }

    foreach (var item in keywords.EnumerateArray())
    {
      if (item.ValueKind == JsonValueKind.String && item.GetString() is { } raw && !string.IsNullOrWhiteSpace(raw))
      {
        candidates.Add(new CatalogueCandidate("keywords", "aperture_library:keywords", raw, raw.Trim(), "string"));
      }
    }
  }

  private static void AddRating(List<CatalogueCandidate> candidates, JsonElement values)
  {
    if (!values.TryGetProperty("mainRating", out var element))
    {
      return;
    }

    var raw = element.ValueKind == JsonValueKind.Number ? element.GetRawText() : element.ToString();
    var (normalized, warning) = MetadataValueNormalization.Normalize("integer", element, raw);
    if (warning is null && normalized is not null
        && int.TryParse(normalized, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rating)
        && rating is >= 1 and <= 5)
    {
      candidates.Add(new CatalogueCandidate("rating", "aperture_library:mainRating", raw, normalized, "number"));
    }
  }

  private static void AddDimensions(List<CatalogueCandidate> candidates, JsonElement values)
  {
    if (!values.TryGetProperty("masterWidth", out var widthElement)
        || !values.TryGetProperty("masterHeight", out var heightElement))
    {
      return;
    }

    var rawWidth = widthElement.ValueKind == JsonValueKind.Number ? widthElement.GetRawText() : widthElement.ToString();
    var rawHeight = heightElement.ValueKind == JsonValueKind.Number ? heightElement.GetRawText() : heightElement.ToString();
    var (normWidth, widthWarning) = MetadataValueNormalization.Normalize("integer", widthElement, rawWidth);
    var (normHeight, heightWarning) = MetadataValueNormalization.Normalize("integer", heightElement, rawHeight);
    if (widthWarning is not null || heightWarning is not null || normWidth is null || normHeight is null
        || !int.TryParse(normWidth, NumberStyles.Integer, CultureInfo.InvariantCulture, out var w) || w <= 0
        || !int.TryParse(normHeight, NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) || h <= 0)
    {
      return;
    }

    candidates.Add(new CatalogueCandidate("image_width", "aperture_library:masterWidth", rawWidth, normWidth, "number"));
    candidates.Add(new CatalogueCandidate("image_height", "aperture_library:masterHeight", rawHeight, normHeight, "number"));
  }

  private static bool TryGetDouble(JsonElement values, string property, out double number, out string raw)
  {
    number = 0;
    raw = string.Empty;
    if (!values.TryGetProperty(property, out var element))
    {
      return false;
    }

    if (element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out number) && double.IsFinite(number))
    {
      raw = element.GetRawText();
      return true;
    }

    if (element.ValueKind == JsonValueKind.String
        && element.GetString() is { } text
        && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number)
        && double.IsFinite(number))
    {
      raw = text;
      return true;
    }

    return false;
  }
}
