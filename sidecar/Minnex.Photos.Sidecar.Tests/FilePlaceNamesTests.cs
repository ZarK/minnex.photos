using System.Text.Json;
using Minnex.Photos.Sidecar;

/// <summary>
/// Place names read from a file's standard XMP and IPTC location fields and from its XMP sidecars:
/// precedence across sidecar, file XMP and file IPTC, country-code validation, missing-country refusal,
/// structured/array LocationCreated values, and <c>file_place_names</c> storage via <c>Replace</c>.
/// </summary>
internal static class FilePlaceNamesTests
{
  public static void Run()
  {
    ReadsAllXmpKeysFromFile();
    ReadsIptcKeysAlone();
    ReadsSidecarAloneAndRespectsPrecedence();
    ValidatesCountryAndCountryCode();
    HandlesArrayAndStructuredLocationCreatedAndCopyNumbers();
    ReplaceWritesUpdatesAndDeletesRows();
    Console.WriteLine("File place name tests passed.");
  }

  private static void ReadsAllXmpKeysFromFile()
  {
    var json = Evidence(new Dictionary<string, object?>
    {
      ["XMP-photoshop:Country"] = "  Norway  ",
      ["XMP-iptcCore:CountryCode"] = "NO",
      ["XMP-photoshop:State"] = "Innlandet",
      ["XMP-photoshop:City"] = "Lom",
      ["XMP-iptcCore:Location"] = "Bøverdalen",
      ["XMP-iptcExt:LocationCreatedLocationName"] = "Galdhøpiggen",
    });

    var names = FilePlaceNames.Of(json);
    Require(names == new FilePlaceNames("Norway", "NO", "Innlandet", "Lom", "Bøverdalen", "Galdhøpiggen"),
        $"All XMP keys in the file should read every value trimmed: {names}.");
  }

  private static void ReadsIptcKeysAlone()
  {
    var json = Evidence(new Dictionary<string, object?>
    {
      ["IPTC:Country-PrimaryLocationName"] = "Japan",
      ["IPTC:Country-PrimaryLocationCode"] = "JPN",
      ["IPTC:Province-State"] = "東京都",
      ["IPTC:City"] = "渋谷区",
      ["IPTC:Sub-location"] = "代々木",
    });

    var names = FilePlaceNames.Of(json);
    Require(names == new FilePlaceNames("Japan", null, "東京都", "渋谷区", "代々木", null),
        $"IPTC keys alone should give country, county, town and local without three-letter code or feature: {names}.");
  }

  private static void ReadsSidecarAloneAndRespectsPrecedence()
  {
    var sidecarOnly = Evidence(
        new Dictionary<string, object?>(),
        ("xmp", new Dictionary<string, object?>
        {
          ["XMP-photoshop:Country"] = "Norway",
          ["XMP-iptcCore:CountryCode"] = "no",
          ["XMP-photoshop:State"] = "Oslo",
          ["XMP-photoshop:City"] = "Oslo",
          ["XMP-iptcCore:Location"] = "Grünerløkka",
          ["XMP-iptcExt:LocationCreatedLocationName"] = "Akerselva",
        }));
    Require(FilePlaceNames.Of(sidecarOnly) == new FilePlaceNames("Norway", "NO", "Oslo", "Oslo", "Grünerløkka", "Akerselva"),
        $"A sidecar alone should give every value: {FilePlaceNames.Of(sidecarOnly)}.");

    // Non-XMP sidecar is ignored; XMP sidecar beats file XMP; file XMP beats file IPTC.
    var precedence = Evidence(
        new Dictionary<string, object?>
        {
          ["XMP-photoshop:Country"] = "File XMP Country",
          ["IPTC:Country-PrimaryLocationName"] = "File IPTC Country",
          ["XMP-photoshop:State"] = "File XMP County",
          ["IPTC:Province-State"] = "File IPTC County",
          ["XMP-photoshop:City"] = "   ",
          ["IPTC:City"] = "File IPTC Town",
          ["IPTC:Sub-location"] = "File IPTC Local",
          ["XMP-iptcExt:LocationCreatedLocationName"] = "File Feature",
        },
        ("json", new Dictionary<string, object?>
        {
          ["XMP-photoshop:Country"] = "Ignored JSON Sidecar",
        }),
        ("xmp", new Dictionary<string, object?>
        {
          ["XMP-photoshop:Country"] = "Sidecar Country",
          ["XMP-iptcCore:Location"] = "Sidecar Local",
        }));
    Require(FilePlaceNames.Of(precedence) == new FilePlaceNames("Sidecar Country", null, "File XMP County", "File IPTC Town", "Sidecar Local", "File Feature"),
        $"Precedence must be XMP sidecar -> file XMP -> file IPTC per field: {FilePlaceNames.Of(precedence)}.");
  }

  private static void ValidatesCountryAndCountryCode()
  {
    var noCountry = Evidence(new Dictionary<string, object?>
    {
      ["XMP-iptcCore:CountryCode"] = "NO",
      ["XMP-photoshop:State"] = "Innlandet",
      ["XMP-photoshop:City"] = "Lom",
      ["XMP-iptcCore:Location"] = "Bøverdalen",
      ["XMP-iptcExt:LocationCreatedLocationName"] = "Galdhøpiggen",
    });
    Require(FilePlaceNames.Of(noCountry) is null, "Names without a country must give null.");

    var blankCountry = Evidence(new Dictionary<string, object?>
    {
      ["XMP-photoshop:Country"] = "   ",
      ["XMP-photoshop:City"] = "Oslo",
    });
    Require(FilePlaceNames.Of(blankCountry) is null, "A whitespace-only country must give null.");

    foreach (var invalid in new[] { "NOR", "n", "12", "N1", "ÆØ" })
    {
      var invalidCode = Evidence(new Dictionary<string, object?>
      {
        ["XMP-photoshop:Country"] = "Norway",
        ["XMP-iptcCore:CountryCode"] = invalid,
      });
      var parsed = FilePlaceNames.Of(invalidCode);
      Require(parsed is { Country: "Norway", CountryCode: null }, $"Invalid CountryCode '{invalid}' must become null: {parsed}.");
    }

    var lower = FilePlaceNames.Of(Evidence(new Dictionary<string, object?>
    {
      ["XMP-photoshop:Country"] = "Norway",
      ["XMP-iptcCore:CountryCode"] = " no ",
    }));
    Require(lower is { Country: "Norway", CountryCode: "NO" }, $"Lowercase two-letter CountryCode 'no' must normalize to 'NO': {lower}.");
  }

  private static void HandlesArrayAndStructuredLocationCreatedAndCopyNumbers()
  {
    var arrayFeature = Evidence(new Dictionary<string, object?>
    {
      ["XMP-photoshop:Copy1:Country"] = "Norway",
      ["XMP-photoshop:Copy2:Country"] = "Second Copy",
      ["XMP-iptcExt:LocationCreatedLocationName"] = new[] { " ", "Galdhøpiggen", "Jotunheimen" },
    });
    var parsedArray = FilePlaceNames.Of(arrayFeature);
    Require(parsedArray is { Country: "Norway", Feature: "Galdhøpiggen" },
        $"Copy1 and first non-empty array entry for LocationCreatedLocationName should be read: {parsedArray}.");

    var structuredFeature = Evidence(new Dictionary<string, object?>
    {
      ["XMP-photoshop:Country"] = "Norway",
      ["XMP-iptcExt:LocationCreated"] = new { LocationName = "Preikestolen" },
    });
    Require(FilePlaceNames.Of(structuredFeature)?.Feature == "Preikestolen",
        $"Structured XMP-iptcExt:LocationCreated object should be read: {FilePlaceNames.Of(structuredFeature)}.");
  }

  private static void ReplaceWritesUpdatesAndDeletesRows()
  {
    using var library = new FaceTestLibrary();
    var item = library.AddItem("place_row");
    var revision = library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", item));

    using var connection = library.Open();
    using (var command = connection.CreateCommand())
    {
      FilePlaceNames.Replace(command, revision, new FilePlaceNames("Norway", "NO", "Innlandet", "Lom", "Bøverdalen", "Galdhøpiggen"));
    }

    Require(library.Scalar<long>("SELECT COUNT(*) FROM file_place_names WHERE revision_id = $rev;", ("$rev", revision)) == 1,
        "Replace with names should insert one row.");
    Require(library.Scalar<string>("SELECT country || '|' || coalesce(country_code,'') || '|' || coalesce(county,'') || '|' || coalesce(town,'') || '|' || coalesce(local,'') || '|' || coalesce(feature,'') FROM file_place_names WHERE revision_id = $rev;", ("$rev", revision))
        == "Norway|NO|Innlandet|Lom|Bøverdalen|Galdhøpiggen",
        "Replace should store every column verbatim.");

    using (var command = connection.CreateCommand())
    {
      FilePlaceNames.Replace(command, revision, new FilePlaceNames("Japan", "JP", "東京都", "渋谷区", null, null));
    }

    Require(library.Scalar<string>("SELECT country || '|' || coalesce(country_code,'') || '|' || coalesce(county,'') || '|' || coalesce(town,'') || '|' || coalesce(local,'') || '|' || coalesce(feature,'') FROM file_place_names WHERE revision_id = $rev;", ("$rev", revision))
        == "Japan|JP|東京都|渋谷区||",
        "Replace with new names should overwrite the existing row.");

    using (var command = connection.CreateCommand())
    {
      FilePlaceNames.Replace(command, revision, null);
    }

    Require(library.Scalar<long>("SELECT COUNT(*) FROM file_place_names WHERE revision_id = $rev;", ("$rev", revision)) == 0,
        "Replace with null should remove the row.");
  }

  private static string Evidence(Dictionary<string, object?> exiftool, params (string Type, Dictionary<string, object?> Output)[] sidecars) =>
      JsonSerializer.Serialize(new
      {
        media = new { exiftool },
        sidecars = sidecars.Select(sidecar => new { name = "IMG.xmp", type = sidecar.Type, form = "full_filename", status = "read", reader = "exiftool", output = sidecar.Output }).ToArray(),
      });

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
