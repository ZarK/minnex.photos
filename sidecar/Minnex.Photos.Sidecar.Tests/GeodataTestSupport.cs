using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using Minnex.Photos.Sidecar;

/// <summary>
/// Writers for small geodata fixtures: Mapbox Vector Tiles, PMTiles version 3 archives, the address
/// register CSV, the place-name and route GML, and GeoJSON regions. Positions are exact so each
/// naming rule can be put at a known distance.
/// </summary>
internal static class GeodataTestSupport
{
  /// <summary>Metres per degree of latitude on the sphere <see cref="GeoMath.Metres"/> uses.</summary>
  public const double MetresPerDegree = 6_371_000 * Math.PI / 180;

  public static (double Lat, double Lon) North(double lat, double lon, double metres) => (lat + (metres / MetresPerDegree), lon);

  public static (double Lat, double Lon) East(double lat, double lon, double metres) =>
          (lat, lon + (metres / (MetresPerDegree * Math.Cos(lat * Math.PI / 180))));

  public static string TempDirectory(string name)
  {
    var path = Path.Combine(Path.GetTempPath(), "minnex.photos", "geodata-tests", $"{name}-{Guid.NewGuid():N}");
    Directory.CreateDirectory(path);
    return path;
  }

  // ---------- vector tiles ----------

  public sealed record TileFeature(ulong? Id, int Type, IReadOnlyDictionary<string, object> Properties, IReadOnlyList<(double Lat, double Lon)> Points);

  public static TileFeature Point(ulong id, double lat, double lon, params (string Key, object Value)[] properties) =>
          new(id, 1, properties.ToDictionary(p => p.Key, p => p.Value), [(lat, lon)]);

  public static TileFeature Line(double lat1, double lon1, double lat2, double lon2, params (string Key, object Value)[] properties) =>
          new(null, 2, properties.ToDictionary(p => p.Key, p => p.Value), [(lat1, lon1), (lat2, lon2)]);

  /// <summary>A vector tile with the given layers; positions are converted to tile coordinates (extent 4096).</summary>
  public static byte[] VectorTile(int z, int x, int y, params (string Name, TileFeature[] Features)[] layers)
  {
    const int extent = 4096;
    var tile = new MemoryStream();
    foreach (var (name, features) in layers)
    {
      var layer = new MemoryStream();
      Field(layer, 15, 2);
      Bytes(layer, 1, Encoding.UTF8.GetBytes(name));
      var keys = new List<string>();
      var values = new List<object>();
      foreach (var feature in features)
      {
        var body = new MemoryStream();
        if (feature.Id is { } id)
        {
          Field(body, 1, id);
        }

        var tags = new MemoryStream();
        foreach (var (key, value) in feature.Properties)
        {
          var k = keys.IndexOf(key);
          if (k < 0)
          {
            k = keys.Count;
            keys.Add(key);
          }

          var v = values.IndexOf(value);
          if (v < 0)
          {
            v = values.Count;
            values.Add(value);
          }

          Varint(tags, (ulong)k);
          Varint(tags, (ulong)v);
        }

        Bytes(body, 2, tags.ToArray());
        Field(body, 3, (ulong)feature.Type);
        var geometry = new MemoryStream();
        long cursorX = 0, cursorY = 0;
        for (var i = 0; i < feature.Points.Count; i++)
        {
          if (i == 0)
          {
            Varint(geometry, (1 << 3) | 1);
          }
          else if (i == 1)
          {
            Varint(geometry, ((ulong)(feature.Points.Count - 1) << 3) | 2);
          }

          var (px, py) = TileCoordinates(feature.Points[i].Lat, feature.Points[i].Lon, z, x, y, extent);
          Varint(geometry, ZigZag(px - cursorX));
          Varint(geometry, ZigZag(py - cursorY));
          (cursorX, cursorY) = (px, py);
        }

        Bytes(body, 4, geometry.ToArray());
        Bytes(layer, 2, body.ToArray());
      }

      foreach (var key in keys)
      {
        Bytes(layer, 3, Encoding.UTF8.GetBytes(key));
      }

      foreach (var value in values)
      {
        var encoded = new MemoryStream();
        switch (value)
        {
          case string text:
            Bytes(encoded, 1, Encoding.UTF8.GetBytes(text));
            break;
          case double number:
            Tag(encoded, 3, 1);
            encoded.Write(BitConverter.GetBytes(number));
            break;
          case long integer:
            Field(encoded, 6, ZigZag(integer));
            break;
          case bool flag:
            Field(encoded, 7, flag ? 1UL : 0UL);
            break;
          default:
            throw new ArgumentException($"Unsupported tile value {value}.");
        }

        Bytes(layer, 4, encoded.ToArray());
      }

      Field(layer, 5, extent);
      Bytes(tile, 3, layer.ToArray());
    }

    return tile.ToArray();
  }

  public static (long X, long Y) TileCoordinates(double lat, double lon, int z, int x, int y, int extent)
  {
    var n = Math.Pow(2, z);
    var worldX = (lon + 180) / 360 * n;
    var r = lat * Math.PI / 180;
    var worldY = (1 - (Math.Log(Math.Tan(r) + (1 / Math.Cos(r))) / Math.PI)) / 2 * n;
    return ((long)Math.Round((worldX - x) * extent), (long)Math.Round((worldY - y) * extent));
  }

  // ---------- PMTiles ----------

  /// <summary>
  /// Writes a PMTiles version 3 archive of gzip-compressed vector tiles. With
  /// <paramref name="leafDirectory"/>, the root directory points to one leaf directory that lists the tiles.
  /// </summary>
  public static void WritePmTiles(string path, IReadOnlyDictionary<(int Z, int X, int Y), byte[]> tiles, int minZoom, int maxZoom, (double West, double South, double East, double North) bounds, bool leafDirectory = false, string metadata = "{}")
  {
    var entries = new List<(ulong TileId, ulong Offset, uint Length)>();
    var data = new MemoryStream();
    foreach (var ((z, x, y), tile) in tiles.OrderBy(t => PmTilesArchive.TileId(t.Key.Z, t.Key.X, t.Key.Y)))
    {
      var compressed = Gzip(tile);
      entries.Add((PmTilesArchive.TileId(z, x, y), (ulong)data.Length, (uint)compressed.Length));
      data.Write(compressed);
    }

    var tileDirectory = Gzip(EncodeDirectory(entries.Select(e => (e.TileId, e.Offset, e.Length, 1u)).ToList()));
    byte[] root;
    byte[] leaves;
    if (leafDirectory)
    {
      leaves = tileDirectory;
      root = Gzip(EncodeDirectory([(entries.Count == 0 ? 0 : entries[0].TileId, 0, (uint)leaves.Length, 0u)]));
    }
    else
    {
      leaves = [];
      root = tileDirectory;
    }

    var meta = Gzip(Encoding.UTF8.GetBytes(metadata));
    var header = new byte[PmTilesHeader.Size];
    "PMTiles"u8.CopyTo(header);
    header[7] = 3;
    ulong rootOffset = PmTilesHeader.Size;
    var metaOffset = rootOffset + (ulong)root.Length;
    var leafOffset = metaOffset + (ulong)meta.Length;
    var dataOffset = leafOffset + (ulong)leaves.Length;
    void U64(int at, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(at), value);
    void E7(int at, double value) => BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(at), (int)Math.Round(value * 1e7));
    U64(8, rootOffset);
    U64(16, (ulong)root.Length);
    U64(24, metaOffset);
    U64(32, (ulong)meta.Length);
    U64(40, leafOffset);
    U64(48, (ulong)leaves.Length);
    U64(56, dataOffset);
    U64(64, (ulong)data.Length);
    U64(72, (ulong)entries.Count);
    U64(80, (ulong)entries.Count);
    U64(88, (ulong)entries.Count);
    header[96] = 1;
    header[97] = PmTilesHeader.CompressionGzip;
    header[98] = PmTilesHeader.CompressionGzip;
    header[99] = PmTilesHeader.TileTypeVector;
    header[100] = (byte)minZoom;
    header[101] = (byte)maxZoom;
    E7(102, bounds.West);
    E7(106, bounds.South);
    E7(110, bounds.East);
    E7(114, bounds.North);
    using var file = File.Create(path);
    file.Write(header);
    file.Write(root);
    file.Write(meta);
    file.Write(leaves);
    data.Position = 0;
    data.CopyTo(file);
  }

  private static byte[] EncodeDirectory(List<(ulong TileId, ulong Offset, uint Length, uint RunLength)> entries)
  {
    var buffer = new MemoryStream();
    Varint(buffer, (ulong)entries.Count);
    ulong last = 0;
    foreach (var entry in entries)
    {
      Varint(buffer, entry.TileId - last);
      last = entry.TileId;
    }

    foreach (var entry in entries)
    {
      Varint(buffer, entry.RunLength);
    }

    foreach (var entry in entries)
    {
      Varint(buffer, entry.Length);
    }

    for (var i = 0; i < entries.Count; i++)
    {
      var contiguous = i > 0 && entries[i].Offset == entries[i - 1].Offset + entries[i - 1].Length;
      Varint(buffer, contiguous ? 0 : entries[i].Offset + 1);
    }

    return buffer.ToArray();
  }

  public static byte[] Gzip(byte[] data)
  {
    var buffer = new MemoryStream();
    using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
    {
      gzip.Write(data);
    }

    return buffer.ToArray();
  }

  // ---------- registers ----------

  public sealed record FixtureAddress(
          double Lat,
          double Lon,
          string Text,
          string Postcode,
          string PostTown,
          string Municipality,
          string MunicipalityNumber,
          string BuiltUpArea = "",
          string LocalAreaNumber = "",
          string LocalArea = "");

  private const string AddressHeader =
          "lokalid;kommunenummer;kommunenavn;adressetype;adressetilleggsnavn;adressetilleggsnavnKilde;adressekode;adressenavn;nummer;bokstav;gardsnummer;bruksnummer;festenummer;undernummer;adresseTekst;adresseTekstUtenAdressetilleggsnavn;EPSG-kode;Nord;Øst;postnummer;poststed;grunnkretsnummer;grunnkretsnavn;soknenummer;soknenavn;organisasjonsnummer;tettstednummer;tettstednavn;valgkretsnummer;valgkretsnavn;oppdateringsdato;datauttaksdato;adresseId;uuidAdresse;atkomstId;uuidAtkomst;atkomstNord;atkomstØst;sommeratkomstId;uuidSommeratkomst;sommeratkomstNord;sommeratkomstØst;vinteratkomstId;uuidVinteratkomst;vinteratkomstNord;vinteratkomstØst";

  /// <summary>The address register CSV as Kartverket writes it: a BOM, 46 columns, upper-case towns.</summary>
  public static string AddressCsv(IEnumerable<FixtureAddress> addresses)
  {
    var builder = new StringBuilder("﻿").Append(AddressHeader).Append('\n');
    var id = 1;
    foreach (var a in addresses)
    {
      var fields = new string[46];
      Array.Fill(fields, string.Empty);
      fields[0] = (id++).ToString(CultureInfo.InvariantCulture);
      fields[1] = a.MunicipalityNumber;
      fields[2] = a.Municipality.ToUpperInvariant();
      fields[3] = "vegadresse";
      fields[14] = a.Text;
      fields[16] = "4258";
      fields[17] = a.Lat.ToString("F6", CultureInfo.InvariantCulture);
      fields[18] = a.Lon.ToString("F6", CultureInfo.InvariantCulture);
      fields[19] = a.Postcode;
      fields[20] = a.PostTown.ToUpperInvariant();
      fields[21] = a.LocalAreaNumber;
      fields[22] = a.LocalArea;
      fields[27] = a.BuiltUpArea;
      builder.Append(string.Join(';', fields)).Append('\n');
    }

    return builder.ToString();
  }

  public sealed record FixturePlace(
          long Number,
          string Type,
          string Name,
          IReadOnlyList<(double Lat, double Lon)> Coordinates,
          string MunicipalityNumber,
          string Municipality,
          string CountyNumber,
          string County,
          string Group = "",
          IReadOnlyList<(string Status, string Language, string[] Spellings)>? Names = null);

  public static FixturePlace PlacePoint(long number, string type, string name, double lat, double lon, string municipalityNumber, string municipality, string countyNumber, string county) =>
          new(number, type, name, [(lat, lon)], municipalityNumber, municipality, countyNumber, county);

  public static FixturePlace PlaceArea(long number, string type, string name, double south, double west, double north, double east, string municipalityNumber, string municipality, string countyNumber, string county) =>
          new(number, type, name, [(south, west), (south, east), (north, east), (north, west), (south, west)], municipalityNumber, municipality, countyNumber, county);

  /// <summary>Stedsnavn GML with the elements the register reads, in Kartverket's order.</summary>
  public static string PlaceNamesGml(IEnumerable<FixturePlace> places)
  {
    var gml = new StringBuilder("""
            <?xml version="1.0" encoding="UTF-8"?>
            <gml:FeatureCollection xmlns:app="https://skjema.geonorge.no/SOSI/produktspesifikasjon/StedsnavnForVanligBruk/20231001" xmlns:gml="http://www.opengis.net/gml/3.2">
              <gml:boundedBy><gml:Envelope srsName="urn:ogc:def:crs:EPSG::4258"><gml:lowerCorner>50 0</gml:lowerCorner><gml:upperCorner>80 40</gml:upperCorner></gml:Envelope></gml:boundedBy>

            """);
    foreach (var place in places)
    {
      var geometry = place.Coordinates.Count == 1
              ? $"<app:posisjon><gml:Point><gml:pos>{Pos(place.Coordinates)}</gml:pos></gml:Point></app:posisjon>"
              : $"<app:område><gml:Polygon><gml:exterior><gml:LinearRing><gml:posList>{Pos(place.Coordinates)}</gml:posList></gml:LinearRing></gml:exterior></gml:Polygon></app:område>";
      var names = place.Names ?? [("hovednavn", "norsk", [place.Name])];
      var nameElements = string.Concat(names.Select(n =>
              $"<app:stedsnavn><app:Stedsnavn><app:navnestatus>{n.Status}</app:navnestatus><app:språk>{n.Language}</app:språk>"
              + string.Concat(n.Spellings.Select(s => $"<app:skrivemåte><app:Skrivemåte><app:komplettskrivemåte>{s}</app:komplettskrivemåte></app:Skrivemåte></app:skrivemåte>"))
              + "</app:Stedsnavn></app:stedsnavn>"));
      gml.Append($"""
                <gml:featureMember><app:Sted gml:id="id{place.Number}">
                  <app:identifikasjon><app:Identifikasjon><app:lokalId>{place.Number}</app:lokalId></app:Identifikasjon></app:identifikasjon>
                  {geometry}
                  {nameElements}
                  <app:navneobjektgruppe>{place.Group}</app:navneobjektgruppe>
                  <app:navneobjekttype>{place.Type}</app:navneobjekttype>
                  <app:vegreferanse><app:Vegreferanse><app:kommunenummer>9999</app:kommunenummer></app:Vegreferanse></app:vegreferanse>
                  <app:kommune><app:Kommune><app:kommunenummer>{place.MunicipalityNumber}</app:kommunenummer><app:kommunenavn>{place.Municipality}</app:kommunenavn><app:fylkesnummer>{place.CountyNumber}</app:fylkesnummer><app:fylkesnavn>{place.County}</app:fylkesnavn></app:Kommune></app:kommune>
                  <app:stedsnummer>{place.Number}</app:stedsnummer>
                </app:Sted></gml:featureMember>

              """);
    }

    gml.Append("</gml:FeatureCollection>\n");
    return gml.ToString();
  }

  public sealed record FixtureRoute(string Element, IReadOnlyList<(double Lat, double Lon)> Line, string[] Names, string Marking, string Grade);

  /// <summary>Tur- og friluftsruter GML with the elements the route register reads.</summary>
  public static string RoutesGml(IEnumerable<FixtureRoute> routes)
  {
    var gml = new StringBuilder("""<?xml version="1.0" encoding="UTF-8"?><gml:FeatureCollection xmlns:app="https://skjema.geonorge.no/SOSI/produktspesifikasjon/TurOgFriluftsruter/20230101" xmlns:gml="http://www.opengis.net/gml/3.2">""");
    var id = 0;
    foreach (var route in routes)
    {
      var info = string.Concat(route.Names.Select(n => $"<app:rutenavn>{n}</app:rutenavn>")) + $"<app:gradering>{route.Grade}</app:gradering>";
      gml.Append($"""<gml:featureMember><app:{route.Element} gml:id="r{id++}"><app:senterlinje><gml:LineString><gml:posList>{Pos(route.Line)}</gml:posList></gml:LineString></app:senterlinje><app:merking>{route.Marking}</app:merking><app:info><app:Info>{info}</app:Info></app:info></app:{route.Element}></gml:featureMember>""");
    }

    gml.Append("</gml:FeatureCollection>");
    return gml.ToString();
  }

  /// <summary>A GeoJSON FeatureCollection of rectangular regions with the admin-1 properties naming reads.</summary>
  public static string RegionsGeoJson(params (string Code, string Name, string CountryCode, string Country, double South, double West, double North, double East)[] regions)
  {
    string N(double value) => value.ToString(CultureInfo.InvariantCulture);
    var features = regions.Select(r =>
            "{\"type\":\"Feature\",\"properties\":{"
            + $"\"adm1_code\":\"{r.Code}\",\"name\":\"{r.Name}\",\"name_en\":\"{r.Name}\",\"iso_a2\":\"{r.CountryCode}\",\"admin\":\"{r.Country}\","
            + $"\"latitude\":{N((r.South + r.North) / 2)},\"longitude\":{N((r.West + r.East) / 2)}}},"
            + "\"geometry\":{\"type\":\"Polygon\",\"coordinates\":[["
            + $"[{N(r.West)},{N(r.South)}],[{N(r.East)},{N(r.South)}],[{N(r.East)},{N(r.North)}],[{N(r.West)},{N(r.North)}],[{N(r.West)},{N(r.South)}]"
            + "]]}}");
    return "{\"type\":\"FeatureCollection\",\"features\":[" + string.Join(',', features) + "]}";
  }

  private static string Pos(IEnumerable<(double Lat, double Lon)> coordinates) =>
          string.Join(' ', coordinates.Select(c => string.Create(CultureInfo.InvariantCulture, $"{c.Lat:F7} {c.Lon:F7}")));

  // ---------- protocol buffers ----------

  private static void Varint(Stream stream, ulong value)
  {
    while (value >= 0x80)
    {
      stream.WriteByte((byte)(value | 0x80));
      value >>= 7;
    }

    stream.WriteByte((byte)value);
  }

  private static ulong ZigZag(long value) => (ulong)((value << 1) ^ (value >> 63));

  private static void Tag(Stream stream, int field, int wire) => Varint(stream, (ulong)((field << 3) | wire));

  private static void Field(Stream stream, int field, ulong value)
  {
    Tag(stream, field, 0);
    Varint(stream, value);
  }

  private static void Bytes(Stream stream, int field, byte[] bytes)
  {
    Tag(stream, field, 2);
    Varint(stream, (ulong)bytes.Length);
    stream.Write(bytes);
  }
}
